package io.github.picospatiallink.files

import com.pico.spatial.ui.platform.stub.SpatialLaunchActivity

class LaunchActivity : SpatialLaunchActivity() {
    override fun onResume() {
        super.onResume()
        try { FileLinkApplication.instance.notifyHostResumed() } catch (_: Exception) {}
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) {
            try { FileLinkApplication.instance.notifyHostResumed() } catch (_: Exception) {}
        }
    }
}
