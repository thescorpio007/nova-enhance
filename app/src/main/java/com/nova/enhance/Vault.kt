package com.nova.enhance

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/**
 * 💳 Card — one saved payment card. CVV is kept like the rest (choice 1b: saved, but only ever readable
 * behind the vault's fingerprint / PIN lock). Everything here lives encrypted on this phone only.
 */
data class Card(
    val id: String,
    val label: String,     // e.g. "Emirates NBD · Visa"
    val number: String,    // full PAN, never shown in full except when filling
    val expiry: String,    // MM/YY
    val name: String,      // cardholder
    val cvv: String        // 3–4 digits
) {
    val brand: String get() = when (number.firstOrNull()) {
        '4' -> "VISA"; '5' -> "MC"; '3' -> "AMEX"; '6' -> "DISC"; else -> "CARD"
    }
    val last4: String get() = number.filter { it.isDigit() }.takeLast(4)
    val masked: String get() = "•••• •••• •••• " + last4
}

/**
 * 💳 Nova Vault — the encrypted card store for the keyboard. Keyboard-only feature.
 *
 *  • Keys live in the Android Keystore (AES-256-GCM), same pattern as the server passwords — never leaves the phone.
 *  • The file is written in getNoBackupFilesDir(), which Android excludes from auto-backup and key/value backup,
 *    so cards are NEVER backed up or synced anywhere.
 *  • The whole store (including CVV) is only decrypted after the user passes the fingerprint / PIN lock in VaultActivity.
 *
 * Designed by A.HAMROUNI
 */
object Vault {
    private const val ALIAS = "nova_vault_key"

    /** One-shot hand-off: VaultActivity drops the chosen value here, the keyboard types it into the focused field and clears it. */
    @Volatile var pending: String? = null

    private fun key(): SecretKey {
        val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (ks.getKey(ALIAS, null) as? SecretKey)?.let { return it }
        val g = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
        g.init(
            KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build()
        )
        return g.generateKey()
    }

    private fun enc(s: String): ByteArray {
        val ci = Cipher.getInstance("AES/GCM/NoPadding").apply { init(Cipher.ENCRYPT_MODE, key()) }
        return ci.iv + ci.doFinal(s.toByteArray(Charsets.UTF_8))
    }

    private fun dec(b: ByteArray): String {
        val ci = Cipher.getInstance("AES/GCM/NoPadding").apply {
            init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, b, 0, 12))
        }
        return String(ci.doFinal(b, 12, b.size - 12), Charsets.UTF_8)
    }

    // Never-backed-up location: the system excludes getNoBackupFilesDir() from all backups.
    private fun file(c: Context) = File(c.noBackupFilesDir, "vault.enc")

    fun load(c: Context): MutableList<Card> {
        val f = file(c)
        if (!f.exists()) return mutableListOf()
        return try {
            val arr = JSONArray(dec(f.readBytes()))
            MutableList(arr.length()) { i ->
                arr.getJSONObject(i).let {
                    Card(
                        it.optString("id"), it.optString("label"), it.optString("number"),
                        it.optString("expiry"), it.optString("name"), it.optString("cvv")
                    )
                }
            }
        } catch (_: Exception) {
            mutableListOf()
        }
    }

    fun save(c: Context, cards: List<Card>) {
        val arr = JSONArray()
        cards.forEach {
            arr.put(
                JSONObject()
                    .put("id", it.id).put("label", it.label).put("number", it.number)
                    .put("expiry", it.expiry).put("name", it.name).put("cvv", it.cvv)
            )
        }
        val f = file(c)
        f.writeBytes(enc(arr.toString()))
        try { f.setReadable(false, false); f.setReadable(true, true) } catch (_: Exception) {}
    }

    fun add(c: Context, card: Card) {
        val l = load(c); l.add(0, card); save(c, l)
    }

    fun remove(c: Context, id: String) {
        save(c, load(c).filterNot { it.id == id })
    }

    fun count(c: Context): Int = try { load(c).size } catch (_: Exception) { 0 }

    fun newId(): String = System.currentTimeMillis().toString(36) + "_" +
        Base64.encodeToString(ByteArray(4).also { java.security.SecureRandom().nextBytes(it) }, Base64.NO_WRAP or Base64.NO_PADDING).trim()
}
