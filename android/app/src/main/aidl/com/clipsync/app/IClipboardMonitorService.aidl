package com.clipsync.app;

import com.clipsync.app.IClipboardEventCallback;

interface IClipboardMonitorService {
    void startMonitoring(IClipboardEventCallback callback);
    void stopMonitoring();
    void pullCurrentNow();
    void destroy();
}
