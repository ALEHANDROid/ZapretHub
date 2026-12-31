package io.github.alehandroid.zaprethub.core

import org.json.JSONObject
import org.junit.jupiter.api.Assertions.assertEquals
import org.junit.jupiter.api.Assertions.assertNull
import org.junit.jupiter.api.Test

class AppUpdateCheckerTest {
    @Test fun requiresStableVersionAndAndroidAsset() {
        val release = JSONObject("""{"tag_name":"v1.7.1","assets":[{"name":"ZapretHub.exe"}]}""")
        assertNull(AppUpdateChecker.releaseVersion(release))
        release.getJSONArray("assets").put(JSONObject().put("name", "ZapretHub-Android.apk"))
        assertEquals("1.7.1", AppUpdateChecker.releaseVersion(release))
        assertEquals("1.2.0", AppUpdateChecker.releaseVersion(release.put("tag_name", "android-v1.2.0")))
        assertNull(AppUpdateChecker.releaseVersion(release.put("tag_name", "v2.0.0-beta")))
    }
}
