plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.gitdrop.app"
    compileSdk = 34

    defaultConfig {
        applicationId = "com.gitdrop.app"
        minSdk = 26
        targetSdk = 34
        versionCode = (project.findProperty("appVersionCode") as String? ?: "3").toInt()
        versionName = (project.findProperty("appVersionName") as String? ?: "2.0.0")
    }

    signingConfigs {
        create("release") {
            storeFile = file("../gitdrop.keystore")
            // GitHub passes an EMPTY string (not null) for a secret that is not set,
            // so "?:" never fell back to the default and the keystore failed to open.
            storePassword = System.getenv("ANDROID_STORE_PASSWORD")?.takeIf { it.isNotBlank() } ?: "gitdrop123"
            keyAlias = "gitdrop"
            keyPassword = System.getenv("ANDROID_KEY_PASSWORD")?.takeIf { it.isNotBlank() } ?: "gitdrop123"
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.getByName("release")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions { jvmTarget = "17" }
}

dependencies {
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.webkit:webkit:1.11.0")
    implementation("androidx.documentfile:documentfile:1.0.1")
}
