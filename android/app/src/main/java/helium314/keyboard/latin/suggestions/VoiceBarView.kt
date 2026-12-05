package helium314.keyboard.latin.suggestions

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Path
import android.graphics.PorterDuff
import android.graphics.PorterDuffColorFilter
import android.graphics.RectF
import android.graphics.Shader
import android.graphics.drawable.Drawable
import android.os.SystemClock
import android.view.HapticFeedbackConstants
import android.view.MotionEvent
import android.view.View
import androidx.core.content.ContextCompat
import androidx.core.graphics.ColorUtils
import helium314.keyboard.latin.R
import helium314.keyboard.latin.common.ColorType
import helium314.keyboard.latin.common.Colors
import helium314.keyboard.latin.whisper.VoiceInputController
import kotlin.math.PI
import kotlin.math.exp
import kotlin.math.hypot
import kotlin.math.min
import kotlin.math.sin

/**
 * Gboard-style voice strip shown over the suggestion strip while dictating: a halftone wave that follows the
 * microphone level, a cancel button on the left and a finish button on the right. While transcribing, the wave
 * settles and a highlight sweeps across it.
 */
@SuppressLint("ViewConstructor")
class VoiceBarView(context: Context) : View(context) {
    enum class Mode { HIDDEN, LISTENING, PROCESSING, MESSAGE }

    var controller: VoiceInputController? = null
    var mode = Mode.HIDDEN
        private set

    private val density = resources.displayMetrics.density
    private fun dp(value: Float) = value * density

    private var backdrop = Color.WHITE
    private var wave = Color.rgb(0x8A, 0x9C, 0xF4)
    private var waveLight = wave
    private var cancelFill = Color.WHITE
    private var micFill = Color.DKGRAY

    private val fillPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val dotPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val buttonPaint = Paint(Paint.ANTI_ALIAS_FLAG)
    private val ringPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply {
        style = Paint.Style.STROKE
        strokeCap = Paint.Cap.ROUND
        strokeWidth = dp(2.5f)
    }
    private val cancelIcon: Drawable = ContextCompat.getDrawable(context, R.drawable.ic_close_rounded)!!.mutate()
    private val micIcon: Drawable = ContextCompat.getDrawable(context, R.drawable.sym_keyboard_voice_rounded)!!.mutate()
    private val textPaint = Paint(Paint.ANTI_ALIAS_FLAG).apply { textSize = dp(16f) }
    private val messagePaint = android.text.TextPaint(Paint.ANTI_ALIAS_FLAG).apply { textSize = dp(15f) }
    private var message = ""
    private var messageLayout: android.text.StaticLayout? = null
    private val hideMessage = Runnable { if (mode == Mode.MESSAGE) { mode = Mode.HIDDEN; fadeOut() } }
    private var shownSource: String? = null
    private var shownLine = ""
    private val wavePath = Path()
    private val arcBounds = RectF()
    private var crests = FloatArray(0)
    private var fillShaderHeight = -1

    private var level = 0f
    private var presence = 0f
    private var startMs = 0L
    private var lastFrameMs = 0L
    private var pressedButton = NONE

    init {
        visibility = GONE
        isClickable = true
        importantForAccessibility = IMPORTANT_FOR_ACCESSIBILITY_YES
    }

    fun applyColors(colors: Colors) {
        backdrop = colors.get(ColorType.MAIN_BACKGROUND)
        wave = colors.get(ColorType.ACTION_KEY_BACKGROUND)
        waveLight = ColorUtils.blendARGB(wave, Color.WHITE, 0.35f)
        cancelFill = colors.get(ColorType.KEY_BACKGROUND)
        val text = colors.get(ColorType.KEY_TEXT)
        micFill = text
        cancelIcon.colorFilter = PorterDuffColorFilter(text, PorterDuff.Mode.SRC_IN)
        micIcon.colorFilter = PorterDuffColorFilter(cancelFill, PorterDuff.Mode.SRC_IN)
        textPaint.color = text
        messagePaint.color = text
        messageLayout = null
        // A soft halo in the strip colour keeps the words readable over the dots.
        textPaint.setShadowLayer(dp(5f), 0f, 0f, backdrop)
        shownSource = null
        fillShaderHeight = -1
        invalidate()
    }

    fun show(newMode: Mode) {
        if (newMode == mode || newMode == Mode.MESSAGE) return
        // A message stays up for its own time even though dictation has ended.
        if (newMode == Mode.HIDDEN && mode == Mode.MESSAGE) return
        removeCallbacks(hideMessage)
        val wasHidden = mode == Mode.HIDDEN || mode == Mode.MESSAGE
        val wasMessage = mode == Mode.MESSAGE
        mode = newMode
        animate().cancel()
        if (newMode == Mode.HIDDEN) {
            fadeOut()
            return
        }
        if (wasHidden) {
            if (visibility != VISIBLE || wasMessage) {
                if (!wasMessage) alpha = 0f
                presence = 0f
                level = 0f
                startMs = SystemClock.uptimeMillis()
            }
            visibility = VISIBLE
            animate().alpha(1f).setDuration(FADE_IN_MS).start()
        }
        contentDescription = if (newMode == Mode.LISTENING) "Listening. Finish on the right, cancel on the left." else "Transcribing"
        lastFrameMs = SystemClock.uptimeMillis()
        postInvalidateOnAnimation()
    }

    /** Shows a short message across the strip for a few seconds; a tap dismisses it. */
    fun showMessage(text: String) {
        removeCallbacks(hideMessage)
        message = text
        messageLayout = null
        mode = Mode.MESSAGE
        pressedButton = NONE
        animate().cancel()
        visibility = VISIBLE
        animate().alpha(1f).setDuration(FADE_IN_MS).start()
        contentDescription = text
        announceForAccessibility(text)
        postDelayed(hideMessage, MESSAGE_MS + 40L * text.length)
        invalidate()
    }

    private fun fadeOut() {
        pressedButton = NONE
        animate().alpha(0f).setDuration(FADE_OUT_MS).withEndAction { if (mode == Mode.HIDDEN) visibility = GONE }.start()
    }

    private fun drawMessage(canvas: Canvas, w: Float, h: Float) {
        val width = (w - dp(32f)).toInt().coerceAtLeast(1)
        val layout = messageLayout?.takeIf { it.width == width } ?: (if (android.os.Build.VERSION.SDK_INT >= 23)
            android.text.StaticLayout.Builder.obtain(message, 0, message.length, messagePaint, width)
                .setAlignment(android.text.Layout.Alignment.ALIGN_CENTER)
                .setMaxLines(2).setEllipsize(android.text.TextUtils.TruncateAt.END).build()
        else @Suppress("DEPRECATION") android.text.StaticLayout(message, messagePaint, width,
            android.text.Layout.Alignment.ALIGN_CENTER, 1f, 0f, false)).also { messageLayout = it }
        canvas.save()
        canvas.translate(dp(16f), (h - layout.height) / 2)
        layout.draw(canvas)
        canvas.restore()
    }

    private val buttonRadius get() = min(height * 0.4f, dp(19f))
    private val cancelCenterX get() = dp(8f) + buttonRadius
    private val micCenterX get() = width - dp(8f) - buttonRadius

    override fun onDraw(canvas: Canvas) {
        val w = width.toFloat()
        val h = height.toFloat()
        if (w <= 0f || h <= 0f) return
        val now = SystemClock.uptimeMillis()
        val dt = ((now - lastFrameMs) / 1000f).coerceIn(0f, 0.05f)
        lastFrameMs = now
        val t = (now - startMs) / 1000f

        // Fast attack and slow release, so the wave jumps with speech and relaxes between words.
        val target = if (mode == Mode.LISTENING) controller?.inputLevel ?: 0f else 0f
        val rate = if (target > level) 22f else 5f
        level += (target - level) * (1f - exp(-dt * rate))
        presence += ((if (mode == Mode.HIDDEN) 0f else 1f) - presence) * (1f - exp(-dt * 9f))

        canvas.drawColor(backdrop)
        if (mode == Mode.MESSAGE) { drawMessage(canvas, w, h); return }
        drawWave(canvas, w, h, t)
        drawLiveText(canvas, h)
        drawButtons(canvas, h, t)

        if (mode != Mode.HIDDEN || alpha > 0f) postInvalidateOnAnimation()
    }

    private fun drawWave(canvas: Canvas, w: Float, h: Float, t: Float) {
        val step = dp(4.5f)
        val columns = (w / step).toInt() + 2
        if (crests.size != columns) crests = FloatArray(columns)
        val processing = mode == Mode.PROCESSING
        val energy = if (processing) 0.2f + 0.06f * sin(t * 3f) else 0.1f + 0.9f * level
        val sweep = ((t * 0.7f) % 1.5f) - 0.25f
        for (i in 0 until columns) {
            val u = i * step / w
            val a = sin(u * 2 * PI.toFloat() * 1.3f - t * 2.2f) * 0.5f + 0.5f
            val b = sin(u * 2 * PI.toFloat() * 2.7f + t * 3.1f + 1.7f) * 0.5f + 0.5f
            val c = sin(u * 2 * PI.toFloat() * 0.6f - t * 1.3f + 0.4f) * 0.5f + 0.5f
            var crest = 0.16f + 0.74f * energy * (0.45f * a + 0.35f * b + 0.2f * c)
            if (processing) crest += 0.3f * exp(-((u - sweep) * (u - sweep)) / 0.012f)
            crests[i] = h * presence * crest.coerceAtMost(0.95f)
        }

        if (fillShaderHeight != height) {
            fillPaint.shader = LinearGradient(0f, 0f, 0f, h,
                ColorUtils.setAlphaComponent(wave, 0x18), ColorUtils.setAlphaComponent(wave, 0xB0), Shader.TileMode.CLAMP)
            fillShaderHeight = height
        }
        wavePath.rewind()
        wavePath.moveTo(0f, h)
        for (i in 0 until columns) wavePath.lineTo(i * step, h - crests[i])
        wavePath.lineTo(w, h)
        wavePath.close()
        canvas.drawPath(wavePath, fillPaint)

        // Halftone dots: full size inside the wave, shrinking to nothing a little above its crest.
        val glow = dp(12f)
        val maxRadius = step * 0.34f
        var row = 0
        var y = h - step / 2
        while (y > 0) {
            val offset = if (row % 2 == 0) 0f else step / 2
            for (i in 0 until columns) {
                val edge = h - crests[i]
                val intensity = if (y >= edge) 1f - 0.45f * ((y - edge) / h) else 1f - (edge - y) / glow
                if (intensity <= 0.05f) continue
                dotPaint.color = ColorUtils.setAlphaComponent(if (y < edge) waveLight else wave, (intensity * 230).toInt())
                canvas.drawCircle(i * step + offset, y, maxRadius * intensity, dotPaint)
            }
            y -= step
            row++
        }
    }

    /** The live transcript, keeping the newest words visible like Gboard. */
    private fun drawLiveText(canvas: Canvas, h: Float) {
        val text = controller?.liveText
        if (text.isNullOrBlank()) return
        val left = cancelCenterX + buttonRadius + dp(12f)
        val right = micCenterX - buttonRadius - dp(16f)
        val room = right - left
        if (room <= dp(24f)) return
        if (text != shownSource) {
            shownSource = text
            var line = text
            if (textPaint.measureText(line) > room) {
                var start = maxOf(0, line.length - 160)
                while (start < line.length && textPaint.measureText("…" + line.substring(start)) > room) start++
                line = "…" + line.substring(start).trimStart()
            }
            shownLine = line
        }
        val baseline = h / 2 - (textPaint.descent() + textPaint.ascent()) / 2
        canvas.drawText(shownLine, left, baseline, textPaint)
    }

    private fun drawButtons(canvas: Canvas, h: Float, t: Float) {
        val radius = buttonRadius
        val cy = h / 2
        val iconHalf = radius * 0.55f

        val cancelScale = if (pressedButton == CANCEL) 0.9f else 1f
        buttonPaint.color = cancelFill
        canvas.drawCircle(cancelCenterX, cy, radius * cancelScale, buttonPaint)
        cancelIcon.setBounds((cancelCenterX - iconHalf).toInt(), (cy - iconHalf).toInt(), (cancelCenterX + iconHalf).toInt(), (cy + iconHalf).toInt())
        cancelIcon.draw(canvas)

        val micX = micCenterX
        if (mode == Mode.LISTENING) {
            // Halo that breathes with your voice.
            buttonPaint.color = ColorUtils.setAlphaComponent(wave, 0x55)
            canvas.drawCircle(micX, cy, radius + dp(1f) + dp(5f) * level, buttonPaint)
        }
        val micScale = if (pressedButton == MIC) 0.9f else 1f
        buttonPaint.color = micFill
        canvas.drawCircle(micX, cy, radius * micScale, buttonPaint)
        micIcon.alpha = if (mode == Mode.PROCESSING) 140 else 255
        micIcon.setBounds((micX - iconHalf).toInt(), (cy - iconHalf).toInt(), (micX + iconHalf).toInt(), (cy + iconHalf).toInt())
        micIcon.draw(canvas)
        if (mode == Mode.PROCESSING) {
            ringPaint.color = ColorUtils.blendARGB(wave, micFill, 0.35f)
            val r = radius + dp(3f)
            arcBounds.set(micX - r, cy - r, micX + r, cy + r)
            canvas.drawArc(arcBounds, (t * 360f) % 360f, 100f, false, ringPaint)
        }
    }

    private fun buttonAt(x: Float, y: Float): Int {
        val reach = buttonRadius + dp(10f)
        val cy = height / 2f
        return when {
            hypot(x - cancelCenterX, y - cy) <= reach -> CANCEL
            hypot(x - micCenterX, y - cy) <= reach -> MIC
            else -> NONE
        }
    }

    @SuppressLint("ClickableViewAccessibility")
    override fun onTouchEvent(event: MotionEvent): Boolean {
        if (mode == Mode.HIDDEN) return false
        if (mode == Mode.MESSAGE) {
            if (event.actionMasked == MotionEvent.ACTION_UP) { removeCallbacks(hideMessage); hideMessage.run(); performClick() }
            return true
        }
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> { pressedButton = buttonAt(event.x, event.y); invalidate() }
            MotionEvent.ACTION_UP -> {
                val button = buttonAt(event.x, event.y)
                if (button != NONE && button == pressedButton) {
                    when (button) {
                        CANCEL -> {
                            performHapticFeedback(HapticFeedbackConstants.KEYBOARD_TAP)
                            controller?.cancelRecording()
                        }
                        MIC -> if (mode == Mode.LISTENING) controller?.stopRecording()
                    }
                    performClick()
                }
                pressedButton = NONE
                invalidate()
            }
            MotionEvent.ACTION_CANCEL -> { pressedButton = NONE; invalidate() }
        }
        // Swallow everything so the suggestions underneath never react while the bar is up.
        return true
    }

    override fun performClick(): Boolean = super.performClick()

    private companion object {
        const val NONE = 0
        const val CANCEL = 1
        const val MIC = 2
        const val FADE_IN_MS = 120L
        const val FADE_OUT_MS = 160L
        const val MESSAGE_MS = 2_200L
    }
}
