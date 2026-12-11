// PhoneMic for Android - the app module: SDK levels, version, release signing and libraries.
import java.util.Properties

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

android {
    namespace = "com.phonemic.app"
    compileSdk = 35

    defaultConfig {
        applicationId = "com.phonemic.app"
        minSdk = 26        // Android 8.0
        targetSdk = 35
        // Raise both with every release. The PC and the phone must run the same PhoneMic (protocol version
        // Frame.PROTOCOL); a mismatch is reported on both screens.
        versionCode = 2
        versionName = "1.1.0"
    }

    signingConfigs {
        // The key file's name, alias and passwords live in keystore.properties next to this file. That file
        // and the key itself are not part of the source (see .gitignore): keep your own copies safe.
        create("release") {
            val secrets = Properties()
            val secretsFile = file("keystore.properties")
            if (secretsFile.exists()) secretsFile.inputStream().use { secrets.load(it) }
            storeFile = file(secrets.getProperty("storeFile", "phonemic-release.jks"))
            storePassword = secrets.getProperty("storePassword", "")
            keyAlias = secrets.getProperty("keyAlias", "phonemic-key")
            keyPassword = secrets.getProperty("keyPassword", "")
        }
    }

    // Release builds are shrunk (R8) and signed with the key above; debug builds use Android's debug key.
    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"))
            signingConfig = signingConfigs.getByName("release")
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions {
        jvmTarget = "17"
    }
    buildFeatures {
        compose = true
    }
}

dependencies {
    // Jetpack Compose and Material 3 for the UI
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.activity:activity-compose:1.9.3")
    implementation(platform("androidx.compose:compose-bom:2024.10.01"))
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.material3:material3")
    // Opus encoder inside the app (Concentus: a pure Java port of libopus, BSD licence)
    implementation("io.github.jaredmdobson:concentus:1.0.2")
    // Google's code scanner, for the PC's quick-connect QR code (runs in Play services; no camera permission)
    implementation("com.google.android.gms:play-services-code-scanner:16.1.0")
    // Play services bring androidx.fragment 1.0, which breaks the permission requests (ActivityResult API
    // needs 1.3+; lint stops release builds over it): a current one takes its place.
    implementation("androidx.fragment:fragment-ktx:1.8.5")

    // Unit tests (app/src/test): JUnit, and org.json because Android's own is not there on the desktop JVM
    testImplementation("junit:junit:4.13.2")
    testImplementation("org.json:json:20240303")
}
