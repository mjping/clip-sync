plugins {
    id("com.android.library")
}

android {
    namespace = "com.clipsync.hiddenstub"
    compileSdk = 35
    defaultConfig {
        minSdk = 29
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}
