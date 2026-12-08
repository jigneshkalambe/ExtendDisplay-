package com.extenddisplay.client

import android.annotation.SuppressLint
import android.media.MediaCodec
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.view.MotionEvent
import android.view.Surface
import android.view.SurfaceHolder
import android.view.SurfaceView
import android.view.View
import android.view.WindowManager
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import java.io.ByteArrayOutputStream
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

class MainActivity : AppCompatActivity(), SurfaceHolder.Callback {

    private lateinit var surfaceView: SurfaceView
    private lateinit var statusText: TextView

    private val running = AtomicBoolean(false)
    private var workerThread: Thread? = null
    private val touchExecutor = Executors.newSingleThreadExecutor()

    @Volatile
    private var outputStream: OutputStream? = null

    @SuppressLint("ClickableViewAccessibility")
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        setContentView(R.layout.activity_main)
        hideSystemBars()

        surfaceView = findViewById(R.id.surfaceView)
        statusText = findViewById(R.id.statusText)
        surfaceView.holder.addCallback(this)

        surfaceView.setOnTouchListener { view, event ->
            val out = outputStream ?: return@setOnTouchListener true
            val width = view.width.coerceAtLeast(1).toFloat()
            val height = view.height.coerceAtLeast(1).toFloat()
            val normX = (event.x / width).coerceIn(0f, 1f)
            val normY = (event.y / height).coerceIn(0f, 1f)

            val type: Byte = when (event.actionMasked) {
                MotionEvent.ACTION_DOWN -> 1
                MotionEvent.ACTION_MOVE -> 2
                MotionEvent.ACTION_UP, MotionEvent.ACTION_CANCEL -> 3
                else -> return@setOnTouchListener true
            }

            touchExecutor.execute {
                try {
                    val buf = ByteBuffer.allocate(9)
                    buf.put(type)
                    buf.putFloat(normX)
                    buf.putFloat(normY)
                    out.write(buf.array())
                    out.flush()
                } catch (_: Exception) {
                    // Socket closed; receiver loop will reconnect
                }
            }
            true
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) hideSystemBars()
    }

    private fun hideSystemBars() {
        WindowCompat.setDecorFitsSystemWindows(window, false)
        WindowInsetsControllerCompat(window, window.decorView).apply {
            hide(WindowInsetsCompat.Type.systemBars())
            systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
        }
    }

    override fun surfaceCreated(holder: SurfaceHolder) {
        startClient(holder.surface)
    }

    override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {
        // MediaCodec handles surface size changes automatically
    }

    override fun surfaceDestroyed(holder: SurfaceHolder) {
        stopClient()
    }

    override fun onDestroy() {
        stopClient()
        touchExecutor.shutdownNow()
        super.onDestroy()
    }

    private fun startClient(surface: Surface) {
        if (running.getAndSet(true)) return
        workerThread = Thread({
            while (running.get()) {
                var socket: Socket? = null
                var codec: MediaCodec? = null
                try {
                    setStatus("Connecting to USB host (127.0.0.1:5555)...")
                    socket = Socket().apply {
                        tcpNoDelay = true
                        connect(InetSocketAddress("127.0.0.1", 5555), 2000)
                    }
                    outputStream = socket.getOutputStream()
                    setStatus(null)

                    codec = createLowLatencyDecoder(surface)
                    streamAndDecode(socket.getInputStream(), codec)
                } catch (_: Exception) {
                    setStatus("Waiting for USB host (127.0.0.1:5555)...")
                } finally {
                    outputStream = null
                    try { codec?.stop() } catch (_: Exception) {}
                    try { codec?.release() } catch (_: Exception) {}
                    try { socket?.close() } catch (_: Exception) {}
                }

                if (running.get()) {
                    try { Thread.sleep(1500) } catch (_: InterruptedException) { break }
                }
            }
        }, "ExtendDisplay-Decoder").apply { start() }
    }

    private fun stopClient() {
        running.set(false)
        workerThread?.interrupt()
        workerThread = null
        outputStream = null
    }

    private fun createLowLatencyDecoder(surface: Surface): MediaCodec {
        val format = MediaFormat.createVideoFormat(MediaFormat.MIMETYPE_VIDEO_AVC, 2400, 1080)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
        }
        return MediaCodec.createDecoderByType(MediaFormat.MIMETYPE_VIDEO_AVC).apply {
            configure(format, surface, null, 0)
            start()
        }
    }

    private fun streamAndDecode(input: InputStream, codec: MediaCodec) {
        val readBuf = ByteArray(65536)
        val nalBuf = ByteArrayOutputStream(131072)
        val info = MediaCodec.BufferInfo()
        var zeroCount = 0
        var started = false

        while (running.get()) {
            val n = input.read(readBuf)
            if (n <= 0) break

            for (i in 0 until n) {
                val b = readBuf[i]
                nalBuf.write(b.toInt())

                if (b.toInt() == 0) {
                    zeroCount++
                } else {
                    if (b.toInt() == 1 && zeroCount >= 2) {
                        val prefixLen = if (zeroCount >= 3) 4 else 3
                        val data = nalBuf.toByteArray()
                        if (started && data.size > prefixLen) {
                            val nalEnd = data.size - prefixLen
                            feedNal(codec, data, 0, nalEnd)
                            drainDecoder(codec, info)
                        }
                        nalBuf.reset()
                        if (prefixLen == 4) {
                            nalBuf.write(0)
                        }
                        nalBuf.write(0)
                        nalBuf.write(0)
                        nalBuf.write(1)
                        started = true
                    }
                    zeroCount = 0
                }
            }
        }
    }

    private fun feedNal(codec: MediaCodec, data: ByteArray, offset: Int, length: Int) {
        if (!running.get()) return
        val index = codec.dequeueInputBuffer(10_000)
        if (index >= 0) {
            val inputBuffer = codec.getInputBuffer(index) ?: return
            inputBuffer.clear()
            inputBuffer.put(data, offset, length)
            codec.queueInputBuffer(index, 0, length, System.nanoTime() / 1000L, 0)
        }
    }

    private fun drainDecoder(codec: MediaCodec, info: MediaCodec.BufferInfo) {
        while (running.get()) {
            val outIndex = codec.dequeueOutputBuffer(info, 0)
            when {
                outIndex >= 0 -> codec.releaseOutputBuffer(outIndex, true)
                outIndex == MediaCodec.INFO_OUTPUT_FORMAT_CHANGED -> continue
                else -> break
            }
        }
    }

    private fun setStatus(message: String?) {
        runOnUiThread {
            if (message == null) {
                statusText.visibility = View.GONE
            } else {
                statusText.text = message
                statusText.visibility = View.VISIBLE
            }
        }
    }
}
