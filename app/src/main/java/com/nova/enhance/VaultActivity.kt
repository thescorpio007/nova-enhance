package com.nova.enhance

import android.app.Activity
import android.app.KeyguardManager
import android.content.ClipData
import android.content.ClipDescription
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.os.PersistableBundle
import android.hardware.biometrics.BiometricPrompt
import android.net.Uri
import android.os.Build
import android.provider.MediaStore
import android.provider.Settings
import android.view.autofill.AutofillManager
import android.os.Bundle
import android.os.CancellationSignal
import android.text.InputType
import androidx.core.content.FileProvider
import com.google.mlkit.vision.common.InputImage
import com.google.mlkit.vision.text.TextRecognition
import com.google.mlkit.vision.text.latin.TextRecognizerOptions
import java.io.File
import android.view.Gravity
import android.view.WindowManager
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast

/**
 * 💳 Nova Vault — opened from the keyboard's 💳 key. Keyboard-only feature.
 *
 *  Flow (choices 1b / 2c / 3):
 *   1. Lock with fingerprint, falling back to the device PIN / pattern / password (framework BiometricPrompt
 *      on API 28+, KeyguardManager confirm-credential on older). No new library — matches the app's androidx-free style.
 *   2. After unlock, list the saved cards. Tapping "Fill number / 📅 Expiry / 🔒 CVV / 👤 Name" drops that value
 *      into Vault.pending and finishes; the keyboard types it into the focused field.
 *   3. Add a card by typing. (📷 Camera scan is added in the next build.)
 *
 *  FLAG_SECURE blocks screenshots / screen-recording of card data. Everything is encrypted on this phone only
 *  and never backed up (see Vault). Designed by A.HAMROUNI
 */
class VaultActivity : Activity() {

    private val REQ_CRED = 7701
    private val REQ_SCAN = 7704
    private var scanUri: Uri? = null
    private lateinit var root: LinearLayout
    private var fromSettings = false
    private val revealed = HashSet<String>()           // "cardId|SLOT" revealed this session
    private var afterAuth: (() -> Unit)? = null         // for the keyguard (< API 28) result path
    private var onAuthFail: (() -> Unit)? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        fromSettings = intent.getBooleanExtra("from_settings", false)
        try {
            // Dark window so there's no white flash behind the unlock sheet.
            window.setBackgroundDrawable(android.graphics.drawable.ColorDrawable(Ui.BG))
            // Never let card data appear in screenshots, recents thumbnails, or screen recordings.
            window.setFlags(WindowManager.LayoutParams.FLAG_SECURE, WindowManager.LayoutParams.FLAG_SECURE)
            Vault.pending = null
            unlock()
        } catch (e: Throwable) {
            ErrorLog.add(this, "vault/open", message = e.javaClass.simpleName + ": " + (e.message ?: ""))
            Toast.makeText(this, "Couldn't open the vault: " + (e.message ?: e.javaClass.simpleName), Toast.LENGTH_LONG).show()
            finish()
        }
    }

    // ---------------------------------------------------------------- unlock (fingerprint + PIN fallback)

    private fun unlock() {
        authenticate("Unlock Nova Vault", "Fingerprint or device PIN to open your cards",
            onOk = { showVault() }, onFail = { finish() })
    }

    /** Fingerprint, with the device PIN / pattern as fallback. Reusable for the initial unlock and for per-detail reveals. */
    @Suppress("DEPRECATION")
    private fun authenticate(title: String, desc: String, onOk: () -> Unit, onFail: () -> Unit = {}) {
        val km = getSystemService(Context.KEYGUARD_SERVICE) as KeyguardManager
        if (!km.isDeviceSecure) {
            Toast.makeText(this, "Set a screen lock (PIN / fingerprint) first — the vault needs it to protect your cards.", Toast.LENGTH_LONG).show()
            onFail(); return
        }
        if (Build.VERSION.SDK_INT >= 28) {
            val b = BiometricPrompt.Builder(this).setTitle(title).setDescription(desc)
            if (Build.VERSION.SDK_INT >= 30) {
                b.setAllowedAuthenticators(
                    android.hardware.biometrics.BiometricManager.Authenticators.BIOMETRIC_STRONG or
                        android.hardware.biometrics.BiometricManager.Authenticators.DEVICE_CREDENTIAL
                )
            } else {
                b.setDeviceCredentialAllowed(true)
            }
            b.build().authenticate(CancellationSignal(), mainExecutor, object : BiometricPrompt.AuthenticationCallback() {
                override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult?) { runOnUiThread { onOk() } }
                override fun onAuthenticationError(code: Int, errString: CharSequence?) { runOnUiThread { onFail() } }
            })
        } else {
            afterAuth = onOk; onAuthFail = onFail
            val i = km.createConfirmDeviceCredentialIntent(title, desc)
            if (i != null) startActivityForResult(i, REQ_CRED) else onFail()
        }
    }

    @Suppress("DEPRECATION", "OVERRIDE_DEPRECATION")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == REQ_SCAN) {
            if (resultCode == Activity.RESULT_OK && scanUri != null) ocrCard(scanUri!!) else showAddForm()
            return
        }
        if (requestCode == REQ_CRED) {
            val ok = afterAuth; val fail = onAuthFail; afterAuth = null; onAuthFail = null
            if (resultCode == Activity.RESULT_OK) ok?.invoke() else fail?.invoke()
        }
    }

    // ---------------------------------------------------------------- vault UI

    private fun showVault() {
        try {
            val scroll = ScrollView(this).apply { setBackgroundColor(Ui.BG) }
            root = Ui.col(this, 16)
            scroll.addView(root)
            setContentView(scroll)
            render()
        } catch (e: Throwable) {
            ErrorLog.add(this, "vault/show", message = e.javaClass.simpleName + ": " + (e.message ?: ""))
            Toast.makeText(this, "Vault error: " + (e.message ?: e.javaClass.simpleName), Toast.LENGTH_LONG).show()
            finish()
        }
    }

    private fun render() {
        root.removeAllViews()

        val head = Ui.row(this)
        head.addView(Ui.text(this, "💳 Nova Vault", 18f, Ui.TEXT, true), Ui.lp(0, weight = 1f))
        head.addView(badge("🔓 unlocked", 0xFF16351F.toInt(), 0xFF8FE6A6.toInt()))
        root.addView(head)

        root.addView(Ui.text(this, "Tap a field to type it into the page or app you came from.", 12.5f, Ui.MUTED),
            Ui.lp(top = Ui.dp(this, 4)))

        autofillBanner()

        val cards = Vault.load(this)
        if (cards.isEmpty()) {
            root.addView(Ui.text(this, "No cards yet. Add one below — it's encrypted on this phone only.", 13f, Ui.MUTED),
                Ui.lp(top = Ui.dp(this, 14)))
        }
        cards.forEach { addCardView(it) }

        // add buttons
        val addRow = Ui.row(this)
        addRow.addView(dashBtn("📷 Scan a card") { scanCard() },
            LinearLayout.LayoutParams(0, Ui.dp(this, 46), 1f).apply { marginEnd = Ui.dp(this@VaultActivity, 8) })
        addRow.addView(dashBtn("⌨ Type a card") { showAddForm() },
            LinearLayout.LayoutParams(0, Ui.dp(this, 46), 1f))
        root.addView(addRow, Ui.lp(top = Ui.dp(this, 14)))

        root.addView(Ui.text(this,
            "🔒 Stored encrypted on this phone only (fingerprint / PIN to open) · never backed up or synced · CVV saved under the same lock.",
            11f, 0xFFFFD47A.toInt()).apply { setLineSpacing(0f, 1.3f) },
            Ui.lp(top = Ui.dp(this, 12)))
    }

    private fun autofillBanner() {
        if (Build.VERSION.SDK_INT < 26) return
        val am = try { getSystemService(AutofillManager::class.java) } catch (_: Exception) { null } ?: return
        val enabled = try { am.hasEnabledAutofillServices() } catch (_: Exception) { false }
        if (enabled) {
            root.addView(Ui.text(this, "⚡ One-tap autofill is ON — Nova offers your cards on card fields in any app or page.",
                11.5f, 0xFF8FE6A6.toInt()).apply { setLineSpacing(0f, 1.3f) }, Ui.lp(top = Ui.dp(this, 12)))
            // Request 2: hand autofill back to Android / Google in one tap.
            val restore = TextView(this).apply {
                text = "↩ Switch back to Android / Google autofill"
                textSize = 12f; setTextColor(Ui.TEXT); gravity = Gravity.CENTER
                setPadding(Ui.dp(context, 14), Ui.dp(context, 10), Ui.dp(context, 14), Ui.dp(context, 10))
                background = Ui.round(Ui.CARD2, Ui.dp(context, 11).toFloat(), Ui.dp(context, 1), 0xFF3A4150.toInt())
                setOnClickListener {
                    try {
                        if (Build.VERSION.SDK_INT >= 28) am.disableAutofillServices()
                        Toast.makeText(context, "Nova removed as autofill. Opening settings so you can pick Google / the system.", Toast.LENGTH_LONG).show()
                        try {
                            val i = Intent(Settings.ACTION_REQUEST_SET_AUTOFILL_SERVICE); i.data = Uri.parse("package:$packageName"); startActivity(i)
                        } catch (_: Exception) {
                            try { startActivity(Intent(Settings.ACTION_SETTINGS)) } catch (_: Exception) {}
                        }
                        render()
                    } catch (_: Exception) {
                        Toast.makeText(context, "Open Settings ▸ Passwords & autofill ▸ Autofill service to switch.", Toast.LENGTH_LONG).show()
                    }
                }
            }
            root.addView(restore, Ui.lp(top = Ui.dp(this, 8)))
            return
        }
        val b = TextView(this).apply {
            text = "⚡ Turn on one-tap autofill\nFill cards on any page or app — not only from this screen"
            textSize = 12.5f; setTextColor(0xFFE7E2FF.toInt()); setLineSpacing(0f, 1.3f)
            gravity = Gravity.CENTER_VERTICAL
            setPadding(Ui.dp(context, 14), Ui.dp(context, 12), Ui.dp(context, 14), Ui.dp(context, 12))
            background = Ui.round(0xFF221E40.toInt(), Ui.dp(context, 12).toFloat(), Ui.dp(context, 1), 0xFF4A3F86.toInt())
            setOnClickListener {
                try {
                    val i = Intent(Settings.ACTION_REQUEST_SET_AUTOFILL_SERVICE)
                    i.data = Uri.parse("package:$packageName")
                    startActivity(i)
                } catch (_: Exception) {
                    try { startActivity(Intent(Settings.ACTION_SETTINGS)) } catch (_: Exception) {
                        Toast.makeText(context, "Open Settings ▸ Passwords & autofill ▸ Autofill service ▸ Nova Enhance", Toast.LENGTH_LONG).show()
                    }
                }
            }
        }
        root.addView(b, Ui.lp(top = Ui.dp(this, 12)))
    }

    private fun addCardView(card: Card) {
        val box = Ui.col(this, 14).apply {
            background = Ui.round(0xFF221E40.toInt(), Ui.dp(context, 14).toFloat(), Ui.dp(context, 1), 0xFF4A3F86.toInt())
        }
        val top = Ui.row(this)
        top.addView(Ui.text(this, card.label.ifBlank { "Card" }, 13f, 0xFFCFC7FF.toInt(), true), Ui.lp(0, weight = 1f))
        top.addView(Ui.text(this, card.brand, 12f, 0xFFCFC7FF.toInt(), true))
        box.addView(top)

        // One row per detail: label · value (masked until unlocked) · 📋 view&copy (fingerprint) · ⌨ fill-into-field
        box.addView(detailRow(card, "Number", CardFields.Slot.NUMBER, card.number, true))
        if (card.expiry.isNotBlank()) box.addView(detailRow(card, "Expiry", CardFields.Slot.EXP, card.expiry, true))
        if (card.cvv.isNotBlank())    box.addView(detailRow(card, "CVV",    CardFields.Slot.CVV, card.cvv, true))
        if (card.name.isNotBlank())   box.addView(detailRow(card, "Name",   CardFields.Slot.NAME, card.name, false))

        val del = TextView(this).apply {
            text = "🗑 Remove card"; gravity = Gravity.CENTER; textSize = 12f
            setTextColor(0xFFFF8E8E.toInt())
            background = Ui.round(0xFF3A2020.toInt(), Ui.dp(context, 11).toFloat())
            setPadding(0, Ui.dp(context, 9), 0, Ui.dp(context, 9))
            setOnClickListener { Vault.remove(this@VaultActivity, card.id); render() }
        }
        box.addView(del, Ui.lp(top = Ui.dp(this, 10)))
        root.addView(box, Ui.lp(top = Ui.dp(this, 12)))
    }

    /** A detail line: label, value (masked for secrets until revealed), a copy button, and (from the keyboard) a fill button. */
    private fun detailRow(card: Card, label: String, slot: CardFields.Slot, value: String, secret: Boolean): LinearLayout {
        val key = card.id + "|" + slot.name
        val shown = !secret || revealed.contains(key)
        val row = Ui.row(this).apply { setPadding(0, Ui.dp(context, 8), 0, 0) }

        row.addView(Ui.text(this, label, 11.5f, Ui.MUTED), LinearLayout.LayoutParams(Ui.dp(this, 62), LinearLayout.LayoutParams.WRAP_CONTENT))
        val display = if (shown) groom(slot, value) else maskFor(slot, value)
        row.addView(Ui.text(this, display, 14.5f, Color.WHITE, true), Ui.lp(0, weight = 1f))

        // 📋 view & copy (fingerprint for secrets)
        row.addView(iconBtn(if (secret && !shown) "👁 Copy" else "📋 Copy") {
            if (secret && !revealed.contains(key)) {
                authenticate("View card detail", "Fingerprint or PIN to reveal $label",
                    onOk = { revealed.add(key); copyDetail(label, value); render() })
            } else {
                copyDetail(label, value)
            }
        })

        // ⌨ fill the field you came from — only meaningful when opened from the keyboard, not from Settings
        if (!fromSettings) row.addView(iconBtn("⌨") {
            Vault.pending = value
            Toast.makeText(this, "Typing it in…", Toast.LENGTH_SHORT).show(); finish()
        })
        return row
    }

    private fun maskFor(slot: CardFields.Slot, value: String) = when (slot) {
        CardFields.Slot.NUMBER -> "•••• " + value.filter { it.isDigit() }.takeLast(4)
        CardFields.Slot.CVV -> "•••"
        CardFields.Slot.EXP -> "••/••"
        else -> value
    }

    private fun groom(slot: CardFields.Slot, value: String) = when (slot) {
        CardFields.Slot.NUMBER -> value.filter { it.isDigit() }.chunked(4).joinToString(" ")
        else -> value
    }

    private fun copyDetail(label: String, value: String) {
        try {
            val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
            val clip = ClipData.newPlainText(label, value)
            if (Build.VERSION.SDK_INT >= 33) {
                clip.description.extras = PersistableBundle().apply { putBoolean(ClipDescription.EXTRA_IS_SENSITIVE, true) }
            }
            cm.setPrimaryClip(clip)
            Toast.makeText(this, "$label copied", Toast.LENGTH_SHORT).show()
        } catch (_: Exception) {
            Toast.makeText(this, "Couldn't copy", Toast.LENGTH_SHORT).show()
        }
    }

    private fun iconBtn(text: String, onClick: () -> Unit) = TextView(this).apply {
        this.text = text; gravity = Gravity.CENTER; textSize = 12f
        setTextColor(0xFFE7E2FF.toInt())
        background = Ui.round(0xFF3A3170.toInt(), Ui.dp(context, 10).toFloat(), Ui.dp(context, 1), 0xFF4A3F86.toInt())
        setPadding(Ui.dp(context, 10), Ui.dp(context, 7), Ui.dp(context, 10), Ui.dp(context, 7))
        setOnClickListener { onClick() }
        layoutParams = LinearLayout.LayoutParams(LinearLayout.LayoutParams.WRAP_CONTENT, LinearLayout.LayoutParams.WRAP_CONTENT)
            .apply { marginStart = Ui.dp(context, 6) }
    }

    // ---------------------------------------------------------------- add-by-typing form

    // ---------------------------------------------------------------- 📷 scan a card by camera (on-device OCR)

    private fun scanCard() {
        try {
            val f = File(cacheDir, "card_scan.jpg")
            if (f.exists()) f.delete()
            val uri = FileProvider.getUriForFile(this, "$packageName.fileprovider", f)
            scanUri = uri
            val i = Intent(MediaStore.ACTION_IMAGE_CAPTURE)
                .putExtra(MediaStore.EXTRA_OUTPUT, uri)
                .addFlags(Intent.FLAG_GRANT_WRITE_URI_PERMISSION)
            if (i.resolveActivity(packageManager) != null) startActivityForResult(i, REQ_SCAN)
            else { Toast.makeText(this, "No camera app found — type the card instead.", Toast.LENGTH_LONG).show(); showAddForm() }
        } catch (e: Exception) {
            ErrorLog.add(this, "vault/scan", message = e.javaClass.simpleName + ": " + (e.message ?: ""))
            Toast.makeText(this, "Couldn't open the camera — type the card instead.", Toast.LENGTH_LONG).show(); showAddForm()
        }
    }

    private fun ocrCard(uri: Uri) {
        Toast.makeText(this, "Reading the card…", Toast.LENGTH_SHORT).show()
        try {
            val image = InputImage.fromFilePath(this, uri)
            TextRecognition.getClient(TextRecognizerOptions.DEFAULT_OPTIONS).process(image)
                .addOnSuccessListener { vt ->
                    val (num, exp, name) = parseCard(vt.text)
                    try { File(cacheDir, "card_scan.jpg").delete() } catch (_: Exception) {}
                    runOnUiThread {
                        showAddForm(num, exp, name)
                        if (num.isBlank()) Toast.makeText(this, "Couldn't read the number clearly — check and complete it.", Toast.LENGTH_LONG).show()
                        else Toast.makeText(this, "Scanned — check the details, add the CVV, and Save.", Toast.LENGTH_LONG).show()
                    }
                }
                .addOnFailureListener { runOnUiThread { Toast.makeText(this, "Couldn't read the card — type it instead.", Toast.LENGTH_LONG).show(); showAddForm() } }
        } catch (e: Exception) {
            ErrorLog.add(this, "vault/ocr", message = e.javaClass.simpleName + ": " + (e.message ?: ""))
            showAddForm()
        }
    }

    /** Pull a card number (Luhn-checked), expiry and cardholder name out of the recognized text. */
    private fun parseCard(text: String): Triple<String, String, String> {
        val num = Regex("(?:\\d[ -]?){13,19}").findAll(text).map { it.value.filter(Char::isDigit) }
            .filter { it.length in 13..19 && luhn(it) }.firstOrNull() ?: ""
        val exp = Regex("(0[1-9]|1[0-2])\\s*/\\s*(\\d{2})").find(text)?.let { it.groupValues[1] + "/" + it.groupValues[2] } ?: ""
        val name = text.lines().map { it.trim() }.firstOrNull { line ->
            Regex("^[A-Z][A-Za-z.'-]+( [A-Z][A-Za-z.'-]+){1,3}$").matches(line) &&
                !Regex("valid|thru|bank|card|visa|master|debit|credit|member|expir|good|platinum|gold|world|signature|electron|maestro", RegexOption.IGNORE_CASE).containsMatchIn(line)
        } ?: ""
        return Triple(num, exp, name)
    }

    private fun luhn(s: String): Boolean {
        var sum = 0; var alt = false
        for (i in s.length - 1 downTo 0) { var d = s[i] - '0'; if (alt) { d *= 2; if (d > 9) d -= 9 }; sum += d; alt = !alt }
        return sum % 10 == 0
    }

    private fun showAddForm(prefNumber: String = "", prefExpiry: String = "", prefName: String = "") {
        root.removeAllViews()
        root.addView(Ui.text(this, "⌨ Add a card", 17f, Ui.TEXT, true))
        root.addView(Ui.text(this, "Saved encrypted on this phone only. Never backed up.", 12f, Ui.MUTED),
            Ui.lp(top = Ui.dp(this, 4)))

        val label = field("Label (e.g. Emirates NBD · Visa)", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_CAP_WORDS)
        val number = field("Card number", InputType.TYPE_CLASS_NUMBER).apply { if (prefNumber.isNotBlank()) setText(prefNumber) }
        val expiry = field("Expiry MM/YY", InputType.TYPE_CLASS_DATETIME).apply { if (prefExpiry.isNotBlank()) setText(prefExpiry) }
        val name = field("Cardholder name", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_CAP_WORDS).apply { if (prefName.isNotBlank()) setText(prefName) }
        val cvv = field("CVV (saved under the lock)", InputType.TYPE_CLASS_NUMBER or InputType.TYPE_NUMBER_VARIATION_PASSWORD)
        listOf(label, number, expiry, name, cvv).forEach { root.addView(it, Ui.lp(top = Ui.dp(this, 10))) }

        val row = Ui.row(this)
        row.addView(solidBtn("Save card", true) {
            val num = number.text.toString().filter { it.isDigit() || it == ' ' }.trim()
            if (num.filter { it.isDigit() }.length < 8) {
                Toast.makeText(this, "Enter a valid card number.", Toast.LENGTH_SHORT).show(); return@solidBtn
            }
            Vault.add(this, Card(Vault.newId(),
                label.text.toString().trim(), num, expiry.text.toString().trim(),
                name.text.toString().trim(), cvv.text.toString().trim()))
            render()
        }, LinearLayout.LayoutParams(0, Ui.dp(this, 46), 1f).apply { marginEnd = Ui.dp(this@VaultActivity, 8) })
        row.addView(solidBtn("Cancel", false) { render() },
            LinearLayout.LayoutParams(0, Ui.dp(this, 46), 1f))
        root.addView(row, Ui.lp(top = Ui.dp(this, 16)))
    }

    private fun field(hint: String, type: Int) = EditText(this).apply {
        this.hint = hint; this.inputType = type
        setHintTextColor(Ui.MUTED); setTextColor(Ui.TEXT); textSize = 15f
        background = Ui.round(Ui.CARD2, Ui.dp(context, 12).toFloat())
        setPadding(Ui.dp(context, 14), Ui.dp(context, 12), Ui.dp(context, 14), Ui.dp(context, 12))
    }

    // ---------------------------------------------------------------- small view helpers

    private fun dashBtn(text: String, onClick: () -> Unit) = TextView(this).apply {
        this.text = text; gravity = Gravity.CENTER; textSize = 12.5f
        setTextColor(0xFFAEE6BD.toInt())
        background = Ui.round(0xFF161B22.toInt(), Ui.dp(context, 12).toFloat(), Ui.dp(context, 1), 0xFF3A4150.toInt())
        setOnClickListener { onClick() }
    }

    private fun solidBtn(text: String, primary: Boolean, onClick: () -> Unit) = TextView(this).apply {
        this.text = text; gravity = Gravity.CENTER; textSize = 14f
        setTextColor(if (primary) Color.WHITE else Ui.TEXT)
        background = Ui.round(if (primary) Ui.ACCENT else Ui.CARD2, Ui.dp(context, 13).toFloat())
        setOnClickListener { onClick() }
    }

    private fun badge(text: String, bg: Int, fg: Int) = TextView(this).apply {
        this.text = text; textSize = 10.5f; setTextColor(fg)
        setPadding(Ui.dp(context, 8), Ui.dp(context, 2), Ui.dp(context, 8), Ui.dp(context, 2))
        background = Ui.round(bg, Ui.dp(context, 7).toFloat(), Ui.dp(context, 1), 0xFF2D5236.toInt())
    }
}
