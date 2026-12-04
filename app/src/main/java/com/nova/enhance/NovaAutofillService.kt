package com.nova.enhance

import android.annotation.TargetApi
import android.app.PendingIntent
import android.content.Intent
import android.os.Build
import android.os.CancellationSignal
import android.service.autofill.AutofillService
import android.service.autofill.Dataset
import android.service.autofill.FillCallback
import android.service.autofill.FillRequest
import android.service.autofill.FillResponse
import android.service.autofill.SaveCallback
import android.service.autofill.SaveRequest
import android.view.autofill.AutofillId
import android.widget.RemoteViews

/**
 * 💳 Nova Vault autofill — the "very good fill". When a page or app shows card fields, Android asks
 * this service; Nova offers a "💳 •••• 1234" chip per saved card. The chip is LOCKED: the card's real
 * digits are never handed out until the user passes fingerprint / PIN (dataset authentication), so the
 * card data stays protected exactly like opening the vault. Then the correct field — number, expiry,
 * CVV, name — is filled, several at once if the form has them.
 *
 * Returns null (offers nothing) for any form without card fields, so it never interferes elsewhere.
 * Designed by A.HAMROUNI
 */
@TargetApi(26)
class NovaAutofillService : AutofillService() {

    override fun onFillRequest(request: FillRequest, cancellationSignal: CancellationSignal, callback: FillCallback) {
        try {
            val ctxs = request.fillContexts
            if (ctxs.isEmpty()) { callback.onSuccess(null); return }
            val structure = ctxs[ctxs.size - 1].structure
            val fields = CardFields.parse(structure)
            if (fields.isEmpty()) { callback.onSuccess(null); return }

            val cards = try { Vault.load(this) } catch (_: Exception) { mutableListOf() }
            if (cards.isEmpty()) { callback.onSuccess(null); return }

            val ids: Array<AutofillId> = fields.values.toTypedArray()
            val slotNames: Array<String> = fields.keys.map { it.name }.toTypedArray()

            val resp = FillResponse.Builder()
            cards.forEachIndexed { index, card ->
                val pres = RemoteViews(packageName, android.R.layout.simple_list_item_1).apply {
                    val label = card.label.ifBlank { "Card" }
                    setTextViewText(android.R.id.text1, "💳 $label · ${card.masked}")
                }
                val authIntent = Intent(this, AutofillAuthActivity::class.java).apply {
                    putExtra("card_id", card.id)
                    putExtra("ids", ids)
                    putExtra("slots", slotNames)
                }
                val flags = if (Build.VERSION.SDK_INT >= 31)
                    PendingIntent.FLAG_CANCEL_CURRENT or PendingIntent.FLAG_MUTABLE
                else
                    PendingIntent.FLAG_CANCEL_CURRENT
                val pi = PendingIntent.getActivity(this, card.id.hashCode() + index, authIntent, flags)

                val ds = Dataset.Builder(pres)
                // Placeholder values; the real values are supplied after the user unlocks (see AutofillAuthActivity).
                for (id in ids) ds.setValue(id, null)
                ds.setAuthentication(pi.intentSender)
                resp.addDataset(ds.build())
            }
            callback.onSuccess(resp.build())
        } catch (e: Exception) {
            try { ErrorLog.add(this, "autofill/fill", message = e.javaClass.simpleName + ": " + (e.message ?: "")) } catch (_: Exception) {}
            callback.onSuccess(null)
        }
    }

    // Saving a card typed into a form is handled in the vault for now; nothing offered here.
    override fun onSaveRequest(request: SaveRequest, callback: SaveCallback) {
        callback.onSuccess()
    }
}
