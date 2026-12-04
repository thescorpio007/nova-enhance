package com.nova.enhance

import android.annotation.TargetApi
import android.app.assist.AssistStructure
import android.view.View
import android.view.autofill.AutofillId

/**
 * Finds credit-card fields in a form so autofill can put the right value in the right box.
 *
 * Detection is layered so it works on both native apps and web pages (Chrome / WebView):
 *   1. Android autofill hints (creditCardNumber, cc-number, cc-exp, cc-csc, …)
 *   2. HTML autocomplete / name / id / placeholder attributes
 *   3. Word heuristics on the field's id, hint and label — but only inside a card context,
 *      so a plain "name" or "number" (e.g. a phone number) is never mistaken for a card field.
 *
 * Designed by A.HAMROUNI
 */
@TargetApi(26)
object CardFields {

    enum class Slot { NUMBER, EXP, EXP_MONTH, EXP_YEAR, CVV, NAME }

    /** The fillable card fields found in the structure, in the order they appear. */
    fun parse(structure: AssistStructure): LinkedHashMap<Slot, AutofillId> {
        val out = LinkedHashMap<Slot, AutofillId>()
        for (i in 0 until structure.windowNodeCount) {
            walk(structure.getWindowNodeAt(i).rootViewNode, out)
        }
        return out
    }

    private fun walk(node: AssistStructure.ViewNode, out: LinkedHashMap<Slot, AutofillId>) {
        val id = node.autofillId
        if (id != null && node.autofillType == View.AUTOFILL_TYPE_TEXT) {
            classify(node)?.let { slot -> if (!out.containsKey(slot)) out[slot] = id }
        }
        for (i in 0 until node.childCount) walk(node.getChildAt(i), out)
    }

    private fun classify(node: AssistStructure.ViewNode): Slot? {
        // 1) explicit autofill hints
        val hints = node.autofillHints?.joinToString(" ")?.lowercase() ?: ""
        // 2) HTML attributes (web forms)
        val html = StringBuilder()
        node.htmlInfo?.attributes?.forEach { p ->
            val n = p.first?.lowercase(); val v = p.second?.lowercase()
            if (n in setOf("autocomplete", "name", "id", "placeholder", "type", "aria-label")) html.append(' ').append(v)
        }
        // 3) native hints / ids / labels
        val native = listOf(node.idEntry, node.hint, node.contentDescription?.toString())
            .joinToString(" ") { it ?: "" }.lowercase()

        val strong = (hints + " " + html).trim()        // trustworthy signals
        val sig = (strong + " " + native).trim()          // everything, for heuristics
        val cardCtx = sig.contains("card") || sig.contains("cc-") || sig.contains("cc_") ||
            sig.contains(" cc ") || sig.contains("credit") || sig.contains("debit") || sig.contains("payment")

        fun has(vararg ks: String) = ks.any { strong.contains(it) }
        fun hasAny(vararg ks: String) = ks.any { sig.contains(it) }

        // Most specific first.
        if (has("creditcardsecuritycode", "cc-csc", "cc-cvc", "cardcvc") ||
            hasAny("cvv", "cvc", "csc", "securitycode", "security code", "card code", "verification")) return Slot.CVV

        if (has("creditcardexpirationmonth", "cc-exp-month", "expmonth", "exp-month")) return Slot.EXP_MONTH
        if (has("creditcardexpirationyear", "cc-exp-year", "expyear", "exp-year")) return Slot.EXP_YEAR
        if (has("creditcardexpirationdate", "cc-exp") || hasAny("expiry", "expiration", "exp date", "exp-date", "mm/yy", "mm / yy", "valid thru", "valid through")) return Slot.EXP

        if (has("creditcardnumber", "cc-number", "cardnumber", "card-number") ||
            (cardCtx && hasAny("number", "pan", "card no", "cardno"))) return Slot.NUMBER

        if (has("cc-name", "ccname") ||
            hasAny("cardholder", "card holder", "name on card", "nameoncard")) return Slot.NAME

        return null
    }

    /** The text to put in a given slot for a card, or null if the card has nothing for it. */
    fun valueFor(slot: Slot, card: Card): String? {
        val digits = card.number.filter { it.isDigit() }
        val exp = card.expiry.trim()
        val mm = exp.filter { it.isDigit() }.take(2)
        val yy = exp.filter { it.isDigit() }.drop(2).take(2)
        return when (slot) {
            Slot.NUMBER -> digits.ifBlank { null }
            Slot.EXP -> exp.ifBlank { null }
            Slot.EXP_MONTH -> mm.ifBlank { null }
            Slot.EXP_YEAR -> yy.ifBlank { null }
            Slot.CVV -> card.cvv.ifBlank { null }
            Slot.NAME -> card.name.ifBlank { null }
        }
    }
}
