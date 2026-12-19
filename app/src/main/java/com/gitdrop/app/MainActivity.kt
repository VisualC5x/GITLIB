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
