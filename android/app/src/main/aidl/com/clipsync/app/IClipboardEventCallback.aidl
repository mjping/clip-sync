package com.clipsync.app;

import android.os.ParcelFileDescriptor;

interface IClipboardEventCallback {
    void onTextChanged(String text, String html, String originEventId);
    void onImageChanged(String mime, in ParcelFileDescriptor pfd, int length, String originEventId);
    void onStatusChanged(boolean active, String message);
}
