plugins {
    id("com.android.application")
}

// APK and AAB always use the same version, including builds from Android Studio.
val releaseVersionCode = System.getenv("RELEASE_VERSION_CODE")?.let { value ->
    requireNotNull(value.toIntOrNull()?.takeIf { it in 9..2100000000 }) {
        "RELEASE_VERSION_CODE must be an integer from 9 to 2100000000 (the v1.0.6 APK uses 8)."
    }
} ?: 9
val releaseVersionName = System.getenv("RELEASE_VERSION_NAME") ?: "1.0.7"
val defaultRelayServerUrl = System.getenv("DEFAULT_RELAY_SERVER_URL") ?: "wss://relay.remote-desktop.co/ws"
val escapedDefaultRelayServerUrl = defaultRelayServerUrl
    .replace("\\", "\\\\")
    .replace("\"", "\\\"")

android {
    namespace = "co.remotedesktop"
    compileSdk = 36

    defaultConfig {
        applicationId = "co.remotedesktop"
        minSdk = 26
        targetSdk = 36
        versionCode = releaseVersionCode
        versionName = releaseVersionName
        buildConfigField("String", "DEFAULT_RELAY_SERVER_URL", "\"$escapedDefaultRelayServerUrl\"")
        // Only tagged releases say when a newer one is out: a local build's
        // default version is always behind.
        buildConfigField("boolean", "UPDATE_CHECKS", (System.getenv("RELEASE_VERSION_NAME") != null).toString())
    }

    signingConfigs {
        create("release") {
            storeFile = file(System.getenv("ANDROID_KEYSTORE_FILE") ?: "release-keystore-not-configured.jks")
            storePassword = System.getenv("ANDROID_KEYSTORE_PASSWORD") ?: ""
            keyAlias = System.getenv("ANDROID_KEY_ALIAS") ?: ""
            keyPassword = System.getenv("ANDROID_KEY_PASSWORD") ?: ""
        }
    }

    buildTypes {
        // A debug build installs beside the release app as its own app: its own
        // id, name and data, so it never replaces the one that is in use.
        debug {
            applicationIdSuffix = ".debug"
            versionNameSuffix = "-debug"
            resValue("string", "app_name", "Remote Desktop (debug)")
        }
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.getByName("release")
        }
    }
    buildFeatures {
        buildConfig = true
        resValues = true
    }
    testOptions {
        unitTests.isIncludeAndroidResources = true
        // Gradle gives a test worker 512 MB unless told otherwise. By 2026-12
        // the Robolectric suite had outgrown that: the worker died after about
        // 720 tests with no word of why, and the classes after it never ran.
        unitTests.all { it.maxHeapSize = "2g" }
    }
    // Kotlin targets the same Java version.
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

dependencies {
    implementation("androidx.appcompat:appcompat:1.7.0")
    implementation("androidx.core:core-ktx:1.13.1")
    // Material 3 widgets (cards, switches, toolbar) for the main UI screens.
    implementation("com.google.android.material:material:1.12.0")
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    // QR scanning for one-tap pairing with the desktop app.
    implementation("com.journeyapps:zxing-android-embedded:4.3.0")
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.robolectric:robolectric:4.16.1")
}
