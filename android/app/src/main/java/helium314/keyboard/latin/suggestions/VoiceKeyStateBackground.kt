package helium314.keyboard.latin.suggestions

import android.graphics.drawable.Drawable
import android.graphics.drawable.GradientDrawable
import android.graphics.drawable.LayerDrawable
import android.os.Build
import android.view.Gravity
import android.view.View
import java.util.WeakHashMap

internal object VoiceKeyStateBackground {
    private val originalBackgrounds = WeakHashMap<View, Drawable?>()

    /** Puts a filled circle behind the voice key's icon, like the key's pressed state, rather than tinting the whole cell. */
    fun show(view: View, color: Int) {
        if (!originalBackgrounds.containsKey(view)) originalBackgrounds[view] = view.background
        val size = (36 * view.resources.displayMetrics.density).toInt()
        val circle = GradientDrawable().apply { shape = GradientDrawable.OVAL; setColor(color); setSize(size, size) }
        view.background = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M)
            LayerDrawable(arrayOf(circle)).apply { setLayerGravity(0, Gravity.CENTER) }
        else circle
    }

    fun clear(view: View) {
        if (originalBackgrounds.containsKey(view)) view.background = originalBackgrounds.remove(view)
    }
}
