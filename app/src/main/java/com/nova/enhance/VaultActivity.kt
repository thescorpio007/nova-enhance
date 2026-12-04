package com.nova.enhance

import android.app.Activity
import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.hardware.biometrics.BiometricPrompt
import android.net.Uri
import android.os.Build
import android.provider.Settings
import android.view.autofill.AutofillManager
import android.os.Bundle
import android.os.CancellationSignal
import android.text.InputType
import android.view.Gravity
import android.view.View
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
    private lateinit var root: LinearLayout

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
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
        val km = getSystemService(Context.KEYGUARD_SERVICE) as KeyguardManager
        if (!km.isDeviceSecure) {
            Toast.makeText(this, "Set a screen lock (PIN / fingerprint) first — the vault needs it to protect your cards.", Toast.LENGTH_LONG).show()
            finish(); return
        }
        if (Build.VERSION.SDK_INT >= 28) biometricUnlock() else keyguardUnlock(km)
    }

    @Suppress("DEPRECATION")
    private fun biometricUnlock() {
        val b = BiometricPrompt.Builder(this)
            .setTitle("Unlock Nova Vault")
            .setDescription("Fingerprint or device PIN to open your cards")
        // Allowed authenticators: fingerprint + device credential (PIN/pattern/password).
        if (Build.VERSION.SDK_INT >= 30) {
            b.setAllowedAuthenticators(
                android.hardware.biometrics.BiometricManager.Authenticators.BIOMETRIC_STRONG or
                    android.hardware.biometrics.BiometricManager.Authenticators.DEVICE_CREDENTIAL
            )
        } else {
            // API 28–29: let the PIN be used if no fingerprint. (No negative button allowed alongside this.)
            b.setDeviceCredentialAllowed(true)
        }
        val prompt = b.build()
        prompt.authenticate(CancellationSignal(), mainExecutor, object : BiometricPrompt.AuthenticationCallback() {
            override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult?) {
                runOnUiThread { showVault() }
            }
            override fun onAuthenticationError(code: Int, errString: CharSequence?) {
                runOnUiThread { finish() }
            }
        })
    }

    @Suppress("DEPRECATION")
    private fun keyguardUnlock(km: KeyguardManager) {
        val i = km.createConfirmDeviceCredentialIntent("Unlock Nova Vault", "Enter your PIN / pattern to open your cards")
        if (i != null) startActivityForResult(i, REQ_CRED) else finish()
    }

    @Suppress("DEPRECATION", "OVERRIDE_DEPRECATION")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == REQ_CRED) {
            if (resultCode == Activity.RESULT_OK) showVault() else finish()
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
        addRow.addView(dashBtn("📷 Scan a card") {
            Toast.makeText(this, "Camera scanning arrives in the next build. For now, add it by typing below.", Toast.LENGTH_LONG).show()
            showAddForm()
        }, LinearLayout.LayoutParams(0, Ui.dp(this, 46), 1f).apply { marginEnd = Ui.dp(this@VaultActivity, 8) })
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
        box.addView(Ui.text(this, card.masked, 16f, Color.WHITE, true), Ui.lp(top = Ui.dp(this, 8)))
        val meta = (if (card.name.isNotBlank()) card.name else "") + (if (card.expiry.isNotBlank()) "  ·  " + card.expiry else "")
        if (meta.isNotBlank()) box.addView(Ui.text(this, meta, 11.5f, 0xFFB9B2E6.toInt()), Ui.lp(top = Ui.dp(this, 5)))

        val r1 = Ui.row(this)
        r1.addView(fillBtn("Fill number", card.number, true), fillLp(true))
        r1.addView(fillBtn("📅 Expiry", card.expiry, false), fillLp(true))
        box.addView(r1, Ui.lp(top = Ui.dp(this, 10)))
        val r2 = Ui.row(this)
        r2.addView(fillBtn("🔒 CVV", card.cvv, false), fillLp(true))
        r2.addView(fillBtn("👤 Name", card.name, false), fillLp(true))
        r2.addView(fillBtn("🗑", "", false, danger = true) {
            Vault.remove(this, card.id); render()
        }, fillLp(false))
        box.addView(r2, Ui.lp(top = Ui.dp(this, 8)))

        root.addView(box, Ui.lp(top = Ui.dp(this, 12)))
    }

    private fun fillLp(grow: Boolean) =
        LinearLayout.LayoutParams(if (grow) 0 else Ui.dp(this, 46), Ui.dp(this, 40), if (grow) 1f else 0f)
            .apply { marginEnd = Ui.dp(this@VaultActivity, 7) }

    // ---------------------------------------------------------------- add-by-typing form

    private fun showAddForm() {
        root.removeAllViews()
        root.addView(Ui.text(this, "⌨ Add a card", 17f, Ui.TEXT, true))
        root.addView(Ui.text(this, "Saved encrypted on this phone only. Never backed up.", 12f, Ui.MUTED),
            Ui.lp(top = Ui.dp(this, 4)))

        val label = field("Label (e.g. Emirates NBD · Visa)", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_CAP_WORDS)
        val number = field("Card number", InputType.TYPE_CLASS_NUMBER)
        val expiry = field("Expiry MM/YY", InputType.TYPE_CLASS_DATETIME)
        val name = field("Cardholder name", InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_CAP_WORDS)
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

    private fun fillBtn(text: String, value: String, primary: Boolean, danger: Boolean = false, onClick: (() -> Unit)? = null) =
        TextView(this).apply {
            this.text = text; gravity = Gravity.CENTER; textSize = 12f
            setTextColor(if (danger) 0xFFFF8E8E.toInt() else if (primary) 0xFFE7E2FF.toInt() else Ui.TEXT)
            background = Ui.round(
                if (danger) 0xFF3A2020.toInt() else if (primary) 0xFF3A3170.toInt() else Ui.CARD2,
                Ui.dp(context, 11).toFloat(), Ui.dp(context, 1),
                if (primary) 0xFF4A3F86.toInt() else Ui.CARD2)
            setOnClickListener {
                if (onClick != null) { onClick(); return@setOnClickListener }
                if (value.isBlank()) { Toast.makeText(context, "Nothing saved for this field.", Toast.LENGTH_SHORT).show(); return@setOnClickListener }
                Vault.pending = value
                Toast.makeText(context, "Typing it in…", Toast.LENGTH_SHORT).show()
                finish()
            }
        }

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
