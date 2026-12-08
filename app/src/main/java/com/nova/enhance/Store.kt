package com.nova.enhance

import android.content.Context
import android.content.SharedPreferences

/** Settings kept privately on the phone (API keys never leave the device except to their own AI). */
class Store(c: Context) {
    /** The app context (the 🧠 words from your PC are read with it). */
    val ctx: Context = c.applicationContext ?: c
    private val sp: SharedPreferences = c.getSharedPreferences("nova_enhance", Context.MODE_PRIVATE)

    // 🔑 Up to 5 keys per AI (slot 1 is "key_<id>", slots 2–5 are "key_<id>_N"). Nova rotates between them when one is busy.
    fun keyAt(p: Provider, slot: Int): String =
        (if (slot <= 1) sp.getString("key_${p.id}", "") else sp.getString("key_${p.id}_$slot", ""))!!.trim()
    fun setKeyAt(p: Provider, slot: Int, v: String) =
        sp.edit().putString(if (slot <= 1) "key_${p.id}" else "key_${p.id}_$slot", v.trim()).apply()
    /** All the keys set for this AI, in order (slot 1 first). */
    fun keys(p: Provider): List<String> = (1..5).map { keyAt(p, it) }.filter { it.isNotBlank() }
    /** The first available key (so single-key callers keep working). */
    fun key(p: Provider): String = keys(p).firstOrNull().orEmpty()
    fun setKey(p: Provider, v: String) = setKeyAt(p, 1, v)

    fun model(p: Provider): String = sp.getString("model_${p.id}", "")!!.ifBlank { p.defaultModel }
    fun setModel(p: Provider, v: String) = sp.edit().putString("model_${p.id}", v.trim()).apply()


    fun hasKey(p: Provider) = keys(p).isNotEmpty()
    fun keyed(): List<Provider> = Providers.all.filter { hasKey(it) }

    /** Selected AI on the enhance screen: a provider id, or "all". */
    var target: String
        get() = sp.getString("target", "gemini")!!
        set(v) = sp.edit().putString("target", v).apply()

    var mode: String
        get() = sp.getString("mode", "grammar")!!
        set(v) = sp.edit().putString("mode", v).apply()

    /** Translate target, as an English language name ("English", "Arabic", "French", "German", or any). */
    var trLang: String
        get() = sp.getString("tr_lang", "English")!!.ifBlank { "English" }
        set(v) { sp.edit().putString("tr_lang", v.trim()).apply(); Modes.lang = v.trim().ifBlank { "English" } }

    init { Modes.lang = sp.getString("tr_lang", "English")!!.ifBlank { "English" } }

    var custom: String
        get() = sp.getString("custom", "")!!
        set(v) = sp.edit().putString("custom", v).apply()

    /** "api" = through API keys, "account" = into the signed-in account, "both". */
    var route: String
        get() = sp.getString("route2", "both")!!
        set(v) = sp.edit().putString("route2", v).apply()

    /** Speaking language for the microphone: "phone" (phone default), "en", "ar", "fr" or "de". */
    var voiceLang: String
        get() = sp.getString("voice2", "phone")!!
        set(v) = sp.edit().putString("voice2", v).apply()

    /** "About me" profile: fields (joined by |), own description, terms to keep as written. */
    var profileFields: String
        get() = sp.getString("p_fields", "")!!
        set(v) = sp.edit().putString("p_fields", v).apply()
    var profileAbout: String
        get() = sp.getString("p_about", "")!!
        set(v) = sp.edit().putString("p_about", v).apply()
    var profileTerms: String
        get() = sp.getString("p_terms", "")!!
        set(v) = sp.edit().putString("p_terms", v).apply()
    var profileAsked: Boolean
        get() = sp.getBoolean("p_asked", false)
        set(v) = sp.edit().putBoolean("p_asked", v).apply()

    /** 🎯 Guided mode in Ask AI: numbered options, strict scope, time limit. */
    var guided: Boolean
        get() = sp.getBoolean("guided", true)
        set(v) = sp.edit().putBoolean("guided", v).apply()
    /** ⏱ Minutes of a guided Ask AI session (0 = no limit). */
    var guidedMin: Int
        get() = sp.getInt("guided_min", 15)
        set(v) = sp.edit().putInt("guided_min", v).apply()

    /** Answer style in Ask AI mode. */
    var askStyle: String
        get() = sp.getString("ask_style", "advise")!!
        set(v) = sp.edit().putString("ask_style", v).apply()

    /** Stronger model for "Think deeper" ("" = not found yet, "-" = none available). */
    fun strongModel(p: Provider): String = sp.getString("strong_${p.id}", "")!!
    fun setStrongModel(p: Provider, v: String) = sp.edit().putString("strong_${p.id}", v).apply()

    /** Quickest Gemini model for voice ("" = not looked up yet). */
    var fastGemini: String
        get() = sp.getString("fast_gemini", "")!!
        set(v) = sp.edit().putString("fast_gemini", v).apply()

    var bubbleOn: Boolean
        get() = sp.getBoolean("bubble", false)
        set(v) = sp.edit().putBoolean("bubble", v).apply()

    var firstRunDone: Boolean
        get() = sp.getBoolean("first_run", false)
        set(v) = sp.edit().putBoolean("first_run", v).apply()
}
