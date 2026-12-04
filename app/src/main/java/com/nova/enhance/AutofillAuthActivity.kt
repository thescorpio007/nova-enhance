package com.nova.enhance

import android.annotation.TargetApi
import android.app.Activity
import android.app.KeyguardManager
import android.content.Context
import android.content.Intent
import android.hardware.biometrics.BiometricPrompt
import android.os.Build
import android.os.Bundle
import android.os.CancellationSignal
import android.service.autofill.Dataset
import android.view.autofill.AutofillId
import android.view.autofill.AutofillManager
import android.view.autofill.AutofillValue
import android.widget.RemoteViews
import android.widget.Toast

/**
 * Invisible activity the autofill chip launches: asks for fingerprint / PIN, then hands Android the
 * real card values for the fields that were found. If the user cancels or fails, nothing is filled.
 * Designed by A.HAMROUNI
 */
@TargetApi(26)
class AutofillAuthActivity : Activity() {

    private val REQ_CRED = 7703
    private var ids: Array<AutofillId> = emptyArray()
    private var slots: Array<String> = emptyArray()
    private var cardId: String = ""

    @Suppress("DEPRECATION")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        try {
            @Suppress("UNCHECKED_CAST")
            ids = (intent.getParcelableArrayExtra("ids") ?: emptyArray()).map { it as AutofillId }.toTypedArray()
            slots = intent.getStringArrayExtra("slots") ?: emptyArray()
            cardId = intent.getStringExtra("card_id") ?: ""
            unlock()
        } catch (e: Throwable) {
            try { ErrorLog.add(this, "autofill/auth", message = e.javaClass.simpleName + ": " + (e.message ?: "")) } catch (_: Exception) {}
            fail()
        }
    }

    private fun unlock() {
        val km = getSystemService(Context.KEYGUARD_SERVICE) as KeyguardManager
        if (!km.isDeviceSecure) {
            Toast.makeText(this, "Set a screen lock first.", Toast.LENGTH_LONG).show(); fail(); return
        }
        if (Build.VERSION.SDK_INT >= 28) biometric() else keyguard(km)
    }

    @Suppress("DEPRECATION")
    private fun biometric() {
        val b = BiometricPrompt.Builder(this)
            .setTitle("Unlock Nova Vault")
            .setDescription("Fingerprint or device PIN to fill your card")
        if (Build.VERSION.SDK_INT >= 30) {
            b.setAllowedAuthenticators(
                android.hardware.biometrics.BiometricManager.Authenticators.BIOMETRIC_STRONG or
                    android.hardware.biometrics.BiometricManager.Authenticators.DEVICE_CREDENTIAL
            )
        } else {
            b.setDeviceCredentialAllowed(true)
        }
        b.build().authenticate(CancellationSignal(), mainExecutor, object : BiometricPrompt.AuthenticationCallback() {
            override fun onAuthenticationSucceeded(result: BiometricPrompt.AuthenticationResult?) { runOnUiThread { deliver() } }
            override fun onAuthenticationError(code: Int, errString: CharSequence?) { runOnUiThread { fail() } }
        })
    }

    @Suppress("DEPRECATION")
    private fun keyguard(km: KeyguardManager) {
        val i = km.createConfirmDeviceCredentialIntent("Unlock Nova Vault", "Enter your PIN / pattern to fill your card")
        if (i != null) startActivityForResult(i, REQ_CRED) else fail()
    }

    @Suppress("DEPRECATION", "OVERRIDE_DEPRECATION")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode == REQ_CRED) { if (resultCode == Activity.RESULT_OK) deliver() else fail() }
    }

    private fun deliver() {
        try {
            val card = Vault.load(this).firstOrNull { it.id == cardId }
            if (card == null) { fail(); return }
            val pres = RemoteViews(packageName, android.R.layout.simple_list_item_1).apply {
                setTextViewText(android.R.id.text1, "💳 ${card.label.ifBlank { "Card" }} · ${card.masked}")
            }
            val ds = Dataset.Builder(pres)
            var any = false
            for (i in ids.indices) {
                val slot = try { CardFields.Slot.valueOf(slots.getOrElse(i) { "" }) } catch (_: Exception) { null } ?: continue
                val v = CardFields.valueFor(slot, card) ?: continue
                ds.setValue(ids[i], AutofillValue.forText(v)); any = true
            }
            if (!any) { fail(); return }
            val reply = Intent().putExtra(AutofillManager.EXTRA_AUTHENTICATION_RESULT, ds.build())
            setResult(Activity.RESULT_OK, reply)
            finish()
        } catch (e: Throwable) {
            try { ErrorLog.add(this, "autofill/deliver", message = e.javaClass.simpleName + ": " + (e.message ?: "")) } catch (_: Exception) {}
            fail()
        }
    }

    private fun fail() { setResult(Activity.RESULT_CANCELED); finish() }
}
