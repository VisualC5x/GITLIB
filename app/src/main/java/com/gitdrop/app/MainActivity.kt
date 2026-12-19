package com.gitdrop.app

import android.Manifest
import android.app.Activity
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ContentValues
import android.os.Environment
import android.provider.MediaStore
import android.provider.Settings
import java.io.File
import java.net.InetAddress
import java.net.ServerSocket
import java.security.MessageDigest
import java.security.SecureRandom
import java.io.FileOutputStream
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.OpenableColumns
import android.webkit.*
import androidx.core.app.NotificationCompat
import androidx.documentfile.provider.DocumentFile
import androidx.webkit.WebViewAssetLoader
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec
import org.json.JSONArray
import org.json.JSONObject

class MainActivity : Activity() {

    companion object {
        var instance: MainActivity? = null
        const val REQ_ZIP = 11
        const val REQ_DIR = 12
        const val REQ_NOTIF = 13
    }

    private lateinit var web: WebView
    private var notifId = 100
    private var pageLoaded = false
    private var pendingShare: String? = null

    /** Files shared to GITLIB from the Android Share sheet: collect them and hand them to the push dialog. */
    private fun handleShare(i: Intent?) {
        if (i == null) return
        if (i.action != Intent.ACTION_SEND && i.action != Intent.ACTION_SEND_MULTIPLE) return
        val uris = ArrayList<Uri>()
        try {
            if (i.action == Intent.ACTION_SEND) {
                (if (Build.VERSION.SDK_INT >= 33) i.getParcelableExtra(Intent.EXTRA_STREAM, Uri::class.java) else @Suppress("DEPRECATION") i.getParcelableExtra<Uri>(Intent.EXTRA_STREAM))?.let { uris.add(it) }
            } else {
                val l = if (Build.VERSION.SDK_INT >= 33) i.getParcelableArrayListExtra(Intent.EXTRA_STREAM, Uri::class.java) else @Suppress("DEPRECATION") i.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM)
                l?.let { uris.addAll(it) }
            }
            val cd = i.clipData
            if (uris.isEmpty() && cd != null) for (k in 0 until cd.itemCount) cd.getItemAt(k).uri?.let { uris.add(it) }
        } catch (_: Exception) {}
        if (uris.isEmpty()) return
        val arr = JSONArray()
        for (u in uris) {
            arr.put(JSONObject().put("path", u.toString()).put("name", queryName(u) ?: (u.lastPathSegment ?: "file")).put("dir", false))
        }
        val js = "(window.__shellQ=window.__shellQ||[]).push(" + JSONObject().put("items", arr) + ");window.onShellPush&&window.onShellPush()"
        i.action = null   // do not handle the same share twice after a rotation
        if (pageLoaded) runJs(js) else pendingShare = js
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleShare(intent)
    }

    fun runJs(js: String) = runOnUiThread { if (::web.isInitialized) web.evaluateJavascript(js, null) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        instance = this
        ensureChannels(this)
        if (Build.VERSION.SDK_INT >= 33 &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), REQ_NOTIF)

        web = WebView(this)
        setContentView(web)
        web.setBackgroundColor(0xFF0D1117.toInt())
        web.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            allowFileAccess = false
            allowContentAccess = false
            mediaPlaybackRequiresUserGesture = false
        }
        val loader = WebViewAssetLoader.Builder()
            .addPathHandler("/assets/", WebViewAssetLoader.AssetsPathHandler(this))
            .build()

        web.webViewClient = object : WebViewClient() {
            override fun onPageFinished(view: WebView, url: String?) {
                pageLoaded = true
                pendingShare?.let { js -> pendingShare = null; view.evaluateJavascript(js, null) }
            }

            override fun shouldInterceptRequest(view: WebView, req: WebResourceRequest): WebResourceResponse? {
                val u = req.url
                if (u.host == "appassets.androidplatform.net" && u.path == "/__file") {
                    val src = u.getQueryParameter("u") ?: return null
                    return try {
                        val s = contentResolver.openInputStream(Uri.parse(src))
                        WebResourceResponse(
                            "application/octet-stream", null, 200, "OK",
                            mapOf("Access-Control-Allow-Origin" to "*"), s
                        )
                    } catch (e: Exception) {
                        WebResourceResponse("text/plain", "utf-8", 404, "Not Found", emptyMap(), "".byteInputStream())
                    }
                }
                return loader.shouldInterceptRequest(u)
            }

            override fun shouldOverrideUrlLoading(view: WebView, req: WebResourceRequest): Boolean {
                if (req.url.host != "appassets.androidplatform.net") {
                    startActivity(Intent(Intent.ACTION_VIEW, req.url)); return true
                }
                return false
            }
        }
        web.addJavascriptInterface(Bridge(), "Android")
        web.loadUrl("https://appassets.androidplatform.net/assets/index.html")
        handleShare(intent)
    }

    @Deprecated("Deprecated in Java")
    override fun onBackPressed() {
        web.evaluateJavascript("window.onBack?window.onBack():false") { r ->
            if (r != "true") moveTaskToBack(true)
        }
    }

    @Deprecated("Deprecated in Java")
    override fun onActivityResult(rc: Int, res: Int, data: Intent?) {
        super.onActivityResult(rc, res, data)
        if (rc != REQ_ZIP && rc != REQ_DIR) return
        val uri = data?.data
        if (res != RESULT_OK || uri == null) {
            runJs("window.onPicked&&window.onPicked(null)"); return
        }
        try {
            contentResolver.takePersistableUriPermission(uri, Intent.FLAG_GRANT_READ_URI_PERMISSION)
        } catch (_: Exception) {}
        val name = if (rc == REQ_DIR) DocumentFile.fromTreeUri(this, uri)?.name else queryName(uri)
        val o = JSONObject().put("kind", if (rc == REQ_DIR) "folder" else "zip")
            .put("uri", uri.toString()).put("name", name ?: "source")
        runJs("window.onPicked&&window.onPicked($o)")
    }

    private fun queryName(uri: Uri): String? = try {
        contentResolver.query(uri, null, null, null, null)?.use { c ->
            val i = c.getColumnIndex(OpenableColumns.DISPLAY_NAME)
            if (c.moveToFirst() && i >= 0) c.getString(i) else null
        }
    } catch (_: Exception) { null }

    override fun onResume() {
        super.onResume()
        if (::web.isInitialized) runJs("window.onResumeApp&&window.onResumeApp()")
    }

    private fun openFollow(url: String, token: String?, accept: String?): HttpURLConnection {
        var u = url; var tok = token; var acc = accept
        for (i in 0 until 6) {
            val c = URL(u).openConnection() as HttpURLConnection
            c.instanceFollowRedirects = false
            c.connectTimeout = 20000; c.readTimeout = 60000
            c.setRequestProperty("User-Agent", "GITLIB")
            if (!tok.isNullOrEmpty()) c.setRequestProperty("Authorization", "Bearer $tok")
            c.setRequestProperty("Accept", if (acc.isNullOrEmpty()) "application/vnd.github+json" else acc)
            val code = c.responseCode
            if (code in 301..308) {
                val l = c.getHeaderField("Location"); c.disconnect()
                if (l == null) throw IOException("Bad redirect")
                u = l; tok = null; acc = "*/*"; continue
            }
            return c
        }
        throw IOException("Too many redirects")
    }

    private fun dlFail(key: String, msg: String) =
        runJs("window.onDl&&window.onDl(${JSONObject.quote(key)},0,'fail',null,${JSONObject.quote(msg)})")

    override fun onDestroy() {
        if (instance === this) instance = null
        super.onDestroy()
    }

    inner class Bridge {
        // ---------- secure token vault: AES-256-GCM key lives in the Android Keystore (hardware-backed where available) ----------
        private fun vaultKey(): SecretKey {
            val ks = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            (ks.getKey("gitlib_vault", null) as? SecretKey)?.let { return it }
            val kg = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore")
            fun spec(strong: Boolean): KeyGenParameterSpec {
                val b = KeyGenParameterSpec.Builder("gitlib_vault", KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                    .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).setKeySize(256)
                if (strong && Build.VERSION.SDK_INT >= 28) b.setIsStrongBoxBacked(true)   // dedicated security chip when the phone has one
                return b.build()
            }
            return try { kg.init(spec(true)); kg.generateKey() } catch (e: Exception) { kg.init(spec(false)); kg.generateKey() }
        }
        private fun vaultPrefs() = getSharedPreferences("gitlib_vault", MODE_PRIVATE)
        @JavascriptInterface
        fun vaultSet(id: String, token: String): Boolean = try {
            if (token.isEmpty()) { vaultPrefs().edit().remove(id).apply(); true } else {
                val c = Cipher.getInstance("AES/GCM/NoPadding"); c.init(Cipher.ENCRYPT_MODE, vaultKey())
                val out = c.iv + c.doFinal(token.toByteArray(Charsets.UTF_8))
                vaultPrefs().edit().putString(id, Base64.encodeToString(out, Base64.NO_WRAP)).apply(); true }
        } catch (e: Exception) { false }
        @JavascriptInterface
        fun vaultGet(id: String): String = try {
            val b = Base64.decode(vaultPrefs().getString(id, null) ?: "", Base64.NO_WRAP)
            if (b.size < 13) "" else {
                val c = Cipher.getInstance("AES/GCM/NoPadding"); c.init(Cipher.DECRYPT_MODE, vaultKey(), GCMParameterSpec(128, b.copyOfRange(0, 12)))
                String(c.doFinal(b.copyOfRange(12, b.size)), Charsets.UTF_8) }
        } catch (e: Exception) { "" }
        @JavascriptInterface
        fun secure(on: Boolean) = runOnUiThread {
            if (on) window.setFlags(android.view.WindowManager.LayoutParams.FLAG_SECURE, android.view.WindowManager.LayoutParams.FLAG_SECURE)
            else window.clearFlags(android.view.WindowManager.LayoutParams.FLAG_SECURE)
        }
        @JavascriptInterface
        fun vaultDel(id: String) { vaultPrefs().edit().remove(id).apply() }
        @JavascriptInterface
        fun vaultClear() { vaultPrefs().edit().clear().apply() }

        // ---------- GitHub OAuth in the browser (authorization code + PKCE, redirect http://localhost:PORT/callback) ----------
        private fun b64u(b: ByteArray) = Base64.encodeToString(b, Base64.URL_SAFE or Base64.NO_PADDING or Base64.NO_WRAP)
        @JavascriptInterface
        fun oauthBrowser(id: Int, clientId: String, scope: String, secretId: String, port: String) {
            Thread {
                var code = 0; var text: String
                var ss: ServerSocket? = null
                try {
                    if (!Regex("^[A-Za-z0-9._-]{8,64}$").matches(clientId)) throw Exception("The Client ID is not valid.")
                    val pt = port.toIntOrNull()?.takeIf { it in 1024..65535 } ?: 8910
                    val secret = vaultGet(secretId)
                    if (secret.isEmpty()) throw Exception("No client secret saved.")
                    val rnd = SecureRandom(); val v = ByteArray(32).also { rnd.nextBytes(it) }; val st = ByteArray(16).also { rnd.nextBytes(it) }
                    val verifier = b64u(v); val state = b64u(st)
                    val challenge = b64u(MessageDigest.getInstance("SHA-256").digest(verifier.toByteArray(Charsets.US_ASCII)))
                    val redirect = "http://localhost:$pt/callback"
                    ss = ServerSocket(pt, 1, InetAddress.getByName("127.0.0.1")); ss.soTimeout = 180000
                    val url = "https://github.com/login/oauth/authorize?client_id=" + Uri.encode(clientId) + "&redirect_uri=" + Uri.encode(redirect) +
                        "&scope=" + Uri.encode(scope) + "&state=" + state + "&code_challenge=" + challenge + "&code_challenge_method=S256"
                    startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
                    var q: Uri? = null; var good = false
                    while (!good) {   // ignore stray requests (favicon etc.) until the real callback arrives
                        val so = ss.accept(); so.soTimeout = 10000
                        val line = so.getInputStream().bufferedReader().readLine() ?: ""
                        val path = line.split(" ").getOrNull(1) ?: "/"
                        val u = Uri.parse("http://localhost$path")
                        val isCb = u.path == "/callback"
                        good = isCb && u.getQueryParameter("state") == state && !u.getQueryParameter("code").isNullOrEmpty()
                        if (isCb) q = u
                        val msg = if (!isCb) "" else "<html><head><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'><title>GITLIB</title></head><body style='background:#010409;color:#e6edf3;font-family:sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0'><div style='text-align:center'><h2>" + (if (good) "GITLIB is connected" else "Sign-in failed") + "</h2><p>Go back to GITLIB.</p></div></body></html>"
                        val body = msg.toByteArray(Charsets.UTF_8)
                        so.getOutputStream().use { o -> o.write(("HTTP/1.1 " + (if (isCb) "200 OK" else "404 Not Found") + "\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\nContent-Length: " + body.size + "\r\nConnection: close\r\n\r\n").toByteArray()); o.write(body) }
                        so.close()
                        if (isCb && !good) break
                    }
                    val cb = q ?: throw Exception("No answer from GitHub.")
                    cb.getQueryParameter("error")?.let { throw Exception(cb.getQueryParameter("error_description") ?: it) }
                    if (!good) throw Exception("GitHub answered with a wrong state. Sign-in was cancelled for safety.")
                    val cn = URL("https://github.com/login/oauth/access_token").openConnection() as HttpURLConnection
                    cn.requestMethod = "POST"; cn.doOutput = true; cn.connectTimeout = 20000; cn.readTimeout = 20000
                    cn.setRequestProperty("Accept", "application/json"); cn.setRequestProperty("User-Agent", "GITLIB")
                    cn.setRequestProperty("Content-Type", "application/x-www-form-urlencoded")
                    val form = "client_id=" + Uri.encode(clientId) + "&client_secret=" + Uri.encode(secret) + "&code=" + Uri.encode(cb.getQueryParameter("code")) +
                        "&redirect_uri=" + Uri.encode(redirect) + "&code_verifier=" + Uri.encode(verifier)
                    cn.outputStream.use { it.write(form.toByteArray(Charsets.UTF_8)) }
                    code = cn.responseCode
                    text = (if (code >= 400) cn.errorStream else cn.inputStream).bufferedReader().use { it.readText() }
                } catch (e: Exception) {
                    code = 0; text = JSONObject().put("error", "failed").put("error_description", e.message ?: "error").toString()
                } finally { try { ss?.close() } catch (e: Exception) { } }
                runJs("window.onOAuth&&window.onOAuth(" + JSONObject().put("id", id).put("code", code).put("text", text).toString() + ")")
            }.start()
        }

        // ---------- GitHub OAuth Device Flow (only these two github.com endpoints) ----------
        @JavascriptInterface
        fun oauthPost(id: Int, path: String, form: String) {
            Thread {
                var code = 0; var text = "error"
                try {
                    if (path != "/login/device/code" && path != "/login/oauth/access_token") throw Exception("blocked")
                    val cn = URL("https://github.com$path").openConnection() as HttpURLConnection
                    cn.requestMethod = "POST"; cn.doOutput = true; cn.connectTimeout = 20000; cn.readTimeout = 20000
                    cn.setRequestProperty("Accept", "application/json"); cn.setRequestProperty("User-Agent", "GITLIB")
                    cn.setRequestProperty("Content-Type", "application/x-www-form-urlencoded")
                    cn.outputStream.use { it.write(form.toByteArray(Charsets.UTF_8)) }
                    code = cn.responseCode
                    text = (if (code >= 400) cn.errorStream else cn.inputStream).bufferedReader().use { it.readText() }
                } catch (e: Exception) { code = 0; text = e.message ?: "error" }
                runJs("window.onOAuth&&window.onOAuth(" + JSONObject().put("id", id).put("code", code).put("text", text).toString() + ")")
            }.start()
        }

        private val flags = Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION

        @JavascriptInterface
        fun pickZip() = runOnUiThread {
            val i = Intent(Intent.ACTION_OPEN_DOCUMENT).apply {
                addCategory(Intent.CATEGORY_OPENABLE)
                type = "*/*"
                putExtra(Intent.EXTRA_MIME_TYPES, arrayOf("application/zip", "application/x-zip-compressed", "application/octet-stream", "application/json", "text/plain"))
                addFlags(flags)
            }
            startActivityForResult(i, REQ_ZIP)
        }

        @JavascriptInterface
        fun pickFolder() = runOnUiThread {
            startActivityForResult(Intent(Intent.ACTION_OPEN_DOCUMENT_TREE).addFlags(flags), REQ_DIR)
        }

        @JavascriptInterface
        fun listTree(uri: String, ignore: String): String {
            val root = DocumentFile.fromTreeUri(this@MainActivity, Uri.parse(uri)) ?: return "[]"
            val ig = ignore.split(",").map { it.trim() }.filter { it.isNotEmpty() }.toSet()
            val arr = JSONArray()
            fun walk(d: DocumentFile, p: String) {
                for (f in d.listFiles()) {
                    val n = f.name ?: continue
                    if (n in ig) continue
                    val path = if (p.isEmpty()) n else "$p/$n"
                    if (f.isDirectory) walk(f, path)
                    else arr.put(JSONObject().put("path", path).put("uri", f.uri.toString()).put("size", f.length()))
                }
            }
            walk(root, "")
            return arr.toString()
        }

        /** Files shared from other apps: one flat list (name, uri, size). Only the content URIs Android handed us are read. */
        @JavascriptInterface
        fun listItems(paths: String, ignore: String, keepRoot: Boolean): String {
            val ig = ignore.split(",").map { it.trim() }.filter { it.isNotEmpty() }.toSet()
            val arr = JSONArray()
            for (raw in paths.split("\n")) {
                val p = raw.trim()
                if (p.isEmpty() || !p.startsWith("content://")) continue
                val u = Uri.parse(p)
                val n = queryName(u) ?: (u.lastPathSegment ?: "file")
                if (n in ig) continue
                var size = 0L
                try { contentResolver.query(u, null, null, null, null)?.use { c -> val k = c.getColumnIndex(OpenableColumns.SIZE); if (c.moveToFirst() && k >= 0) size = c.getLong(k) } } catch (_: Exception) {}
                arr.put(JSONObject().put("path", n).put("uri", p).put("size", size))
            }
            return arr.toString()
        }

        @JavascriptInterface
        fun startKeepAlive(title: String, text: String) = startSvc(title, text, -1)

        @JavascriptInterface
        fun progress(title: String, text: String, pct: Int) = startSvc(title, text, pct)

        private fun startSvc(title: String, text: String, pct: Int) {
            val i = Intent(this@MainActivity, PushService::class.java)
                .putExtra("title", title).putExtra("text", text).putExtra("pct", pct)
            try {
                if (Build.VERSION.SDK_INT >= 26) startForegroundService(i) else startService(i)
            } catch (_: Exception) {}
        }

        @JavascriptInterface
        fun stopKeepAlive() {
            try { startService(Intent(this@MainActivity, PushService::class.java).setAction("STOP")) } catch (_: Exception) {}
        }

        /** Temporary notification: swipe it away or tap it to open the app. */
        @JavascriptInterface
        fun notifyDone(title: String, text: String) {
            val open = PendingIntent.getActivity(
                this@MainActivity, 0,
                Intent(this@MainActivity, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
                PendingIntent.FLAG_IMMUTABLE
            )
            val n = NotificationCompat.Builder(this@MainActivity, CH_DONE)
                .setSmallIcon(R.drawable.ic_stat)
                .setLargeIcon(largeIcon(this@MainActivity))
                .setColor(0xFF8B949E.toInt())
                .setContentTitle(title).setContentText(text)
                .setStyle(NotificationCompat.BigTextStyle().bigText(text))
                .setAutoCancel(true).setOngoing(false)
                .setContentIntent(open)
                .build()
            getSystemService(NotificationManager::class.java).notify(notifId++, n)
        }

        @JavascriptInterface
        fun openUrl(u: String) {
            try { startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(u)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)) } catch (_: Exception) {}
        }

        /** Text download (build logs). GitHub redirects logs to a signed URL, so redirects are followed without the token. */
        @JavascriptInterface
        fun httpText(id: Int, url: String, token: String, accept: String) {
            Thread {
                val o = JSONObject().put("id", id)
                try {
                    val c = openFollow(url, token, accept)
                    val code = c.responseCode
                    val st = if (code < 400) c.inputStream else c.errorStream
                    val bytes = st?.readBytes() ?: ByteArray(0)
                    val tail = if (bytes.size > 600000) bytes.copyOfRange(bytes.size - 600000, bytes.size) else bytes
                    o.put("code", code).put("text", String(tail, Charsets.UTF_8))
                } catch (e: Exception) {
                    o.put("code", 0).put("text", e.message ?: "error")
                }
                runJs("window.onHttp&&window.onHttp($o)")
            }.start()
        }

        /** Saves a text file (the app backup) into Downloads/GITLIB and returns where it went. */
        @JavascriptInterface
        fun saveText(name: String, text: String): String = try {
            val bytes = text.toByteArray(Charsets.UTF_8)
            if (Build.VERSION.SDK_INT >= 29) {
                val cv = ContentValues().apply {
                    put(MediaStore.Downloads.DISPLAY_NAME, name)
                    put(MediaStore.Downloads.MIME_TYPE, "application/octet-stream")
                    put(MediaStore.Downloads.RELATIVE_PATH, "Download/GITLIB")
                }
                val u = contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, cv)!!
                contentResolver.openOutputStream(u)!!.use { it.write(bytes) }
                "Download/GITLIB/$name"
            } else {
                val f = File(getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS), name)
                FileOutputStream(f).use { it.write(bytes) }
                f.absolutePath
            }
        } catch (e: Exception) { "" }

        /** Saves a release asset or artifact into Downloads/GITLIB. */
        @JavascriptInterface
        fun download(key: String, url: String, token: String, name: String, accept: String) {
            Thread {
                try {
                    val c = openFollow(url, token, accept)
                    if (c.responseCode >= 400) { dlFail(key, "HTTP ${c.responseCode}"); return@Thread }
                    val total = c.contentLengthLong
                    val mime = if (name.endsWith(".apk", true)) "application/vnd.android.package-archive" else (MimeTypeMap.getSingleton().getMimeTypeFromExtension(name.substringAfterLast('.', "").lowercase()) ?: "application/octet-stream")
                    val outUri: Uri
                    val out: java.io.OutputStream
                    if (Build.VERSION.SDK_INT >= 29) {
                        val cv = ContentValues().apply {
                            put(MediaStore.Downloads.DISPLAY_NAME, name)
                            put(MediaStore.Downloads.MIME_TYPE, mime)
                            put(MediaStore.Downloads.RELATIVE_PATH, "Download/GITLIB")
                            put(MediaStore.Downloads.IS_PENDING, 1)
                        }
                        outUri = contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, cv)!!
                        out = contentResolver.openOutputStream(outUri)!!
                    } else {
                        val f = File(getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS), name)
                        out = FileOutputStream(f); outUri = Uri.fromFile(f)
                    }
                    var done = 0L; var last = 0L
                    c.inputStream.use { ins ->
                        out.use { o ->
                            val buf = ByteArray(65536)
                            while (true) {
                                val n = ins.read(buf); if (n < 0) break
                                o.write(buf, 0, n); done += n
                                val now = System.currentTimeMillis()
                                if (now - last > 300) {
                                    last = now
                                    val p = if (total > 0) (done * 100 / total).toInt() else -1
                                    runJs("window.onDl&&window.onDl(${JSONObject.quote(key)},$p,'run')")
                                }
                            }
                        }
                    }
                    if (Build.VERSION.SDK_INT >= 29) {
                        contentResolver.update(outUri, ContentValues().apply { put(MediaStore.Downloads.IS_PENDING, 0) }, null, null)
                    }
                    runJs("window.onDl&&window.onDl(${JSONObject.quote(key)},100,'done',${JSONObject.quote(outUri.toString())},${JSONObject.quote(name)})")
                } catch (e: Exception) {
                    dlFail(key, e.message ?: "error")
                }
            }.start()
        }

        @JavascriptInterface
        fun installApk(uri: String) = runOnUiThread {
            if (!packageManager.canRequestPackageInstalls()) {
                startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:$packageName")))
                return@runOnUiThread
            }
            try {
                startActivity(
                    Intent(Intent.ACTION_VIEW).setDataAndType(Uri.parse(uri), "application/vnd.android.package-archive")
                        .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION or Intent.FLAG_ACTIVITY_NEW_TASK)
                )
            } catch (_: Exception) {}
        }

        @JavascriptInterface
        fun perms(): String = JSONObject()
            .put("notif", Build.VERSION.SDK_INT < 33 || checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED)
            .put("install", packageManager.canRequestPackageInstalls()).toString()

        @JavascriptInterface
        fun askNotif() = runOnUiThread {
            val prefs = getSharedPreferences("gd", MODE_PRIVATE)
            val asked = prefs.getBoolean("askedNotif", false)
            if (Build.VERSION.SDK_INT >= 33 && (!asked || shouldShowRequestPermissionRationale(Manifest.permission.POST_NOTIFICATIONS))) {
                prefs.edit().putBoolean("askedNotif", true).apply()
                requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), REQ_NOTIF)
            } else {
                startActivity(Intent(Settings.ACTION_APP_NOTIFICATION_SETTINGS).putExtra(Settings.EXTRA_APP_PACKAGE, packageName))
            }
        }

        @JavascriptInterface
        fun askInstall() = runOnUiThread {
            startActivity(Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES, Uri.parse("package:$packageName")))
        }

        @JavascriptInterface
        fun version(): String = try { packageManager.getPackageInfo(packageName, 0).versionName ?: "0" } catch (e: Exception) { "0" }

        @JavascriptInterface
        fun platform(): String = "android"
    }
}
