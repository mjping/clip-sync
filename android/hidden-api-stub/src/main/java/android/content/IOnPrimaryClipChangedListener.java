package android.content;

import android.os.Binder;
import android.os.IBinder;
import android.os.IInterface;
import android.os.RemoteException;

/**
 * Compile-only stub matching framework android.content.IOnPrimaryClipChangedListener.
 * Linked via compileOnly so the real framework class from BootClassLoader is used at runtime.
 */
public interface IOnPrimaryClipChangedListener extends IInterface {
    void dispatchPrimaryClipChanged() throws RemoteException;

    abstract class Stub extends Binder implements IOnPrimaryClipChangedListener {
        public Stub() {
            throw new RuntimeException("STUB");
        }

        @Override
        public IBinder asBinder() {
            throw new RuntimeException("STUB");
        }
    }
}
