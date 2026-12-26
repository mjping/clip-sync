package com.clipsync.app;

import com.clipsync.app.IClipboardEventCallback;

interface IClipboardMonitorService {
    // Shizuku UserService requires transaction code 16777114 for destroy()
    void destroy() = 16777114;
    void startMonitoring(IClipboardEventCallback callback) = 1;
    void stopMonitoring() = 2;
    void pullCurrentNow() = 3;
}
