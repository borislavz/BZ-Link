package com.bzlink.master

import android.content.Intent
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.viewModels
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import com.bzlink.master.ui.MasterApp
import com.bzlink.master.ui.SessionViewModel

class MainActivity : ComponentActivity() {
    private val viewModel: SessionViewModel by viewModels()

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge()
        WindowCompat.setDecorFitsSystemWindows(window, true)
        val controller = WindowInsetsControllerCompat(window, window.decorView)
        controller.hide(WindowInsetsCompat.Type.navigationBars())
        controller.systemBarsBehavior =
            WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE

        setContent {
            MasterApp(viewModel)
        }
        maybeRunProof(intent)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        maybeRunProof(intent)
    }

    /** adb: am start … --es proof_host 10.0.2.2 [--es proof_upload auto] */
    private fun maybeRunProof(intent: Intent?) {
        val host = intent?.getStringExtra("proof_host")?.trim().orEmpty()
        if (host.isEmpty()) return
        val upload = intent?.getStringExtra("proof_upload")?.trim().orEmpty().ifEmpty { "auto" }
        val port = intent?.getStringExtra("proof_port")?.trim().orEmpty().ifEmpty { "19500" }
        viewModel.runProofConnectAndUpload(host, port, upload)
    }

    override fun onDestroy() {
        if (isFinishing) {
            viewModel.disconnect()
        }
        super.onDestroy()
    }
}
